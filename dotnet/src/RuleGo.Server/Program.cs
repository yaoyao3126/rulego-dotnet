using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.FileProviders;
using RuleGo.Server;

var configFile = args.SkipWhile(a => a != "-c").Skip(1).FirstOrDefault() ?? Environment.GetEnvironmentVariable("RULEGO_CONFIG");
if (args.Contains("-v")) { Console.WriteLine("RuleGo Server v1.0.0 (.NET)"); return; }

var config = ServerConfig.Load(configFile);
#if WITH_AI
RuleGo.AI.AiComponents.Register();
#endif
var logger = new ServerLogger(config.LogFile);
config.EnsureSecrets(logger);

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<ILogger>(logger);
builder.Services.AddSingleton(_ => new NodePool(RuleEngine.NewConfig(c => c.Logger = logger)));
builder.Services.AddSingleton<WorkspaceManager>();
builder.Services.AddSingleton(sp => ServerEndpoint.Create(config, logger, sp.GetRequiredService<NodePool>()));
builder.Services.AddHttpClient("marketplace", c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddAuthentication(RuleGoAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, RuleGoAuthHandler>(RuleGoAuthHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    var (host, port) = RestEndpoint.ParseAddress(config.Server);
    if (host is null) k.ListenAnyIP(port); else k.Listen(host, port);
});

var app = builder.Build();
var rest = app.Services.GetRequiredService<RestEndpoint>();
var origins = config.CorsAllowOrigins.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

// Cross-origin pages must not drive the management API or MCP: rule chains can run commands.
app.Use(async (http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/api/v1") && http.Request.Headers.Origin.ToString() is { Length: > 0 } origin)
    {
        var same = Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.Authority.Equals(http.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
        if (!same && !origins.Contains("*") && !origins.Contains(origin, StringComparer.OrdinalIgnoreCase)) { http.Response.StatusCode = 403; await http.Response.WriteAsync("cross-origin request denied"); return; }
        if (!same)
        {
            http.Response.Headers.AccessControlAllowOrigin = origin;
            http.Response.Headers.Vary = "Origin";
            http.Response.Headers.AccessControlAllowHeaders = "Authorization,Content-Type";
            http.Response.Headers.AccessControlAllowMethods = "GET,POST,DELETE,OPTIONS";
            if (HttpMethods.IsOptions(http.Request.Method)) { http.Response.StatusCode = 204; return; }
        }
    }
    await next();
});
app.UseWebSockets();
foreach (var item in config.ResourceMapping.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
{
    if (item.Split('=', StringSplitOptions.TrimEntries) is not [var url, var dir] || !Directory.Exists(dir)) continue;
    var path = "/" + url.Replace("*filepath", "").Trim('/');
    app.UseFileServer(new FileServerOptions { RequestPath = path, FileProvider = new PhysicalFileProvider(Path.GetFullPath(dir)) });
}
// Routing must come after static files: the fallback route matches everything, and static files skip matched requests.
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/", () => Results.Redirect(Directory.Exists("./editor") ? "/editor/" : "/ui/"));
app.MapRuleGoApi();
// Routes that rule chains publish on the shared server.
app.MapFallback("{*path}", async http => { if (!await rest.TryHandleAsync(http)) http.Response.StatusCode = 404; });

if (config.NodePoolFile.Length > 0) app.Services.GetRequiredService<NodePool>().Load(File.ReadAllText(config.NodePoolFile));
app.Services.GetRequiredService<WorkspaceManager>().LoadAll();
if (!config.RequireAuth && !(config.Server.StartsWith("127.", StringComparison.Ordinal) || config.Server.StartsWith("localhost", StringComparison.Ordinal) || config.Server.StartsWith("[::1]", StringComparison.Ordinal)))
    logger.Warn($"require_auth is off: anyone who can reach {config.Server} can manage rule chains as '{config.DefaultUsername}'");
logger.Info($"RuleGo-Server now running at http://{(config.Server.StartsWith(':') ? "127.0.0.1" : "")}{config.Server}");
app.Run();

public partial class Program;

internal static class ServerEndpoint
{
    /// <summary>The REST endpoint chains borrow through ref://{server}. Its socket belongs to this application.</summary>
    public static RestEndpoint Create(ServerConfig config, ILogger logger, NodePool pool)
    {
        var ep = new RestEndpoint { Hosted = true };
        ep.Init(RuleEngine.NewConfig(c => c.Logger = logger), new Configuration { ["server"] = config.Server });
        ep.StartAsync().GetAwaiter().GetResult();
        if (config.ShareHttpServer) pool.AddNode(ep);
        return ep;
    }
}
