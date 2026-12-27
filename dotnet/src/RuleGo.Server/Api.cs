using System.Globalization;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Options = RuleGo.Types.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RuleGo.Components.Action;
namespace RuleGo.Server;

/// <summary>"Bearer {apiKey}" or "Bearer {jwt}"; anonymous requests act as the default user unless require_auth is set.</summary>
public sealed class RuleGoAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ServerConfig config)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "RuleGo";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = AuthorizationHeader();
        if (header.Length == 0) return config.RequireAuth ? AuthenticateResult.NoResult() : Success(config.DefaultUsername);
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return AuthenticateResult.Fail("illegal token");
        var token = header["Bearer ".Length..].Trim();
        var user = config.GetUsernameByApiKey(token) ?? await JwtUsername(token).ConfigureAwait(false);
        return user is { Length: > 0 } ? Success(user) : AuthenticateResult.Fail("illegal token");
    }

    /// <summary>The Authorization header; for WebSocket requests, which browsers cannot give headers, also ?token=.</summary>
    private string AuthorizationHeader()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.Length > 0 || !Context.WebSockets.IsWebSocketRequest) return header;
        return Request.Query["token"].ToString() is { Length: > 0 } q ? "Bearer " + q : "";
    }

    /// <summary>The username claim of a valid token signed with the server's key, else null.</summary>
    private async Task<string?> JwtUsername(string token)
    {
        var r = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config.JwtSecretKey)), ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidIssuer = config.JwtIssuer, ValidateAudience = false, ClockSkew = TimeSpan.FromSeconds(30),
        }).ConfigureAwait(false);
        return r.IsValid && r.Claims.TryGetValue("username", out var name) ? name as string : null;
    }

    private AuthenticateResult Success(string username) =>
        AuthenticateResult.Success(new(new(new ClaimsIdentity([new Claim(ClaimTypes.Name, username)], Scheme.Name)), Scheme.Name));

    public static (string Token, long ExpiresAt) CreateToken(ServerConfig config, string username)
    {
        var expires = DateTime.UtcNow.AddMilliseconds(config.JwtExpireTime);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dict { ["username"] = username }, Issuer = config.JwtIssuer, Expires = expires,
            SigningCredentials = new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config.JwtSecretKey)), SecurityAlgorithms.HmacSha256),
        });
        return (token, new DateTimeOffset(expires).ToUnixTimeSeconds());
    }
}

public sealed record LoginRequest(string Username = "", string Password = "");

public static class Api
{
    private static IResult Json(object? value) => Results.Text(GoJson.Serialize(value), "application/json", Encoding.UTF8);
    private static IResult Raw(string json) => Results.Text(json, "application/json", Encoding.UTF8);
    private static IResult Bad(string message, int status = 400) => Results.Text(message, "text/plain", Encoding.UTF8, status);
    internal static Dict ToDict<T>(this Page<T> p) => new() { ["total"] = p.Total, ["page"] = p.PageNo, ["size"] = p.Size, ["items"] = p.Items };
    private static int Int(this HttpContext c, string key, int dflt) => int.TryParse(c.Request.Query[key], out var v) ? v : dflt;
    private static string Q(this HttpContext c, string key) => c.Request.Query[key].ToString().Trim();
    /// <summary>Cancelled when the client leaves or the server stops; an open stream would hold up the shutdown for 30 seconds.</summary>
    internal static CancellationTokenSource StreamLifetime(this HttpContext c) => CancellationTokenSource.CreateLinkedTokenSource(
        c.RequestAborted, c.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
    private static bool? QBool(this HttpContext c, string key) => Cast.TryParseBool(c.Q(key), out var b) ? b : null;
    private static async Task<string> Body(this HttpContext c) { using var r = new StreamReader(c.Request.Body); return await r.ReadToEndAsync(c.RequestAborted).ConfigureAwait(false); }

    public static void MapRuleGoApi(this WebApplication app)
    {
        var config = app.Services.GetRequiredService<ServerConfig>();
        var logger = app.Services.GetRequiredService<ILogger>();
        var spaces = app.Services.GetRequiredService<WorkspaceManager>();

        MapLogin(app, config);
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        api.AddEndpointFilter((ctx, next) => InWorkspace(ctx, next, spaces, logger));
        static Workspace W(HttpContext c) => (Workspace)c.Items[typeof(Workspace)]!;

        MapComponents(api, config, spaces, W);
        MapRules(api, config, W);
        MapLogs(api, W);
        MapLocales(api, config);
        MapSharedNodes(api, W);
        if (config.Mcp.Enable) MapMcp(app, config, spaces);
    }

    private static void MapLogin(WebApplication app, ServerConfig config) => app.MapPost("/api/v1/login", ([FromBody] LoginRequest r) =>
    {
        var user = r.Username.Trim();
        if (!config.CheckPassword(user, r.Password.Trim())) return Bad("unauthorized for:" + user, 401);
        var (token, expires) = RuleGoAuthHandler.CreateToken(config, user);
        return Json(new Dict { ["token"] = token, ["expiresAt"] = expires });
    });

    /// <summary>Resolves the caller's workspace once per request, and turns engine and storage errors into 400 responses.</summary>
    private static async ValueTask<object?> InWorkspace(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next, WorkspaceManager spaces, ILogger logger)
    {
        var name = ctx.HttpContext.User.Identity?.Name ?? "";
        if (spaces.Get(name) is not { } ws) return Bad("no found username for:" + name);
        ctx.HttpContext.Items[typeof(Workspace)] = ws;
        try { return await next(ctx).ConfigureAwait(false); }
        catch (Exception e) when (e is RuleGoException or IOException or UnauthorizedAccessException)
        {
            logger.Error($"{ctx.HttpContext.Request.Method} {ctx.HttpContext.Request.Path}: {e.Message}");
            return Bad(e.Message);
        }
    }

    private static void MapLogs(RouteGroupBuilder api, Func<HttpContext, Workspace> w)
    {
        api.MapGet("/logs/debug", (HttpContext c) => Json(w(c).DebugData.GetPage(c.Q("chainId"), c.Q("nodeId"), c.Int("size", 20), c.Int("page", 1))));
        api.MapGet("/logs/runs", (HttpContext c) =>
        {
            if (c.Q("id") is not { Length: > 0 } id) return Json(w(c).RunLogs.List(c.Q("chainId"), c.Int("page", 1), c.Int("size", 20)).ToDict());
            return w(c).RunLogs.Get(c.Q("chainId"), id) is { } log ? Json(log) : Bad("run log not found", 404);
        });
        api.MapDelete("/logs/runs", (HttpContext c) => { w(c).RunLogs.Delete(c.Q("chainId"), c.Q("id")); return Results.Ok(); });
        api.Map("/logs/ws/{chainId}/{clientId}", async (HttpContext c, string chainId, string clientId) =>
        {
            if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
            await DebugSocket(c, w(c), chainId, clientId).ConfigureAwait(false);
        });
    }

    private static void MapLocales(RouteGroupBuilder api, ServerConfig config)
    {
        string LocalePath(HttpContext c) => Path.Combine(config.DataDir, "locales", Names.Require(c.Q("lang") is { Length: > 0 } l ? l : "zh_cn", "lang") + ".json");
        api.MapGet("/locales", (HttpContext c) => Raw(Fs.Load(LocalePath(c)) is { } b ? Encoding.UTF8.GetString(b) : "{}"));
        api.MapPost("/locales", async (HttpContext c) =>
        {
            var body = await c.Body().ConfigureAwait(false);
            GoJson.Parse(body);
            Fs.Save(LocalePath(c), Encoding.UTF8.GetBytes(body));
            return Results.Ok();
        });
    }

    private static void MapSharedNodes(RouteGroupBuilder api, Func<HttpContext, Workspace> w)
    {
        foreach (var kind in SharedNodeStore.Kinds)
        {
            api.MapGet($"/share-nodes/{kind}", (HttpContext c) => Json(w(c).SharedNodes.List(kind, c.Q("keywords"), c.Int("page", 1), c.Int("size", 20)).ToDict()));
            api.MapGet($"/share-nodes/{kind}/{{id}}", (HttpContext c, string id) => Raw(w(c).SharedNodes.Get(kind, id)));
            api.MapPost($"/share-nodes/{kind}", async (HttpContext c) => { w(c).SharedNodes.Upsert(kind, await c.Body().ConfigureAwait(false)); return Results.Ok(); });
            api.MapDelete($"/share-nodes/{kind}/{{id}}", (HttpContext c, string id) => { w(c).SharedNodes.Delete(kind, id); return Results.Ok(); });
        }
    }

    private static void MapComponents(RouteGroupBuilder api, ServerConfig config, WorkspaceManager spaces, Func<HttpContext, Workspace> w)
    {
        api.MapGet("/components", (HttpContext c) => Json(new Dict
        {
            ["endpoints"] = EndpointRegistry.Default.GetComponentForms().Sorted(),
            ["nodes"] = w(c).RuleConfig.ComponentsRegistry!.GetComponentForms().Sorted(),
            ["tools"] = null,
            ["builtins"] = new Dict
            {
                ["functions"] = new Dict { ["functionName"] = FunctionsNode.Functions.Names() },
                ["endpoints"] = new Dict { ["inProcessors"] = Processors.In.Names.ToList(), ["outProcessors"] = Processors.Out.Names.ToList() },
                ["nodePool"] = spaces.NodePool.GetAllDef(),
            },
        }));
        api.MapGet("/shared-nodes", (HttpContext c) => Json(spaces.NodePool.GetAllDef()));

        IResult Components(HttpContext c, Page<RuleChain> page, bool checkMine)
        {
            if (checkMine)
            {
                var installed = w(c).RuleConfig.ComponentsRegistry!.GetComponentForms();
                foreach (var item in page.Items)
                    if (installed.GetComponent(item.Info.Id) is { } form)
                    {
                        item.Info.PutAdditionalInfo("installed", true);
                        if (Str.ToString(item.Info.GetAdditionalInfo("version")) != form.Version) item.Info.PutAdditionalInfo("upgraded", true);
                    }
            }
            return Json(page.ToDict());
        }

        api.MapGet("/dynamic-components", (HttpContext c) => Components(c, w(c).Components.List(c.Q("keywords"), null, null, c.Int("size", 20), c.Int("page", 1)), true));
        api.MapGet("/dynamic-components/{id}", (HttpContext c, string id) => w(c).Components.Get(id) is { } dsl ? Raw(dsl) : Bad("component not found: " + id));
        api.MapPost("/dynamic-components/{id}", async (HttpContext c, string id) => { w(c).InstallComponent(id, await c.Body().ConfigureAwait(false), upgrade: true); return Results.Ok(); });
        api.MapDelete("/dynamic-components/{id}", (HttpContext c, string id) => { w(c).UninstallComponent(id); return Results.Ok(); });

        // Without a configured marketplace, the default user's own components and chains are the catalogue.
        Workspace Catalogue(HttpContext c) => spaces.Get(config.DefaultUsername) ?? w(c);
        api.MapGet("/marketplace/components", async (HttpContext c, IHttpClientFactory http) => Components(c, config.MarketplaceBaseUrl.Length > 0
            ? await Market(c, http, "components").ConfigureAwait(false) : Catalogue(c).Components.List(c.Q("keywords"), null, null, c.Int("size", 20), c.Int("page", 1)), c.QBool("checkMy") ?? false));
        api.MapGet("/marketplace/chains", async (HttpContext c, IHttpClientFactory http) => Json((config.MarketplaceBaseUrl.Length > 0
            ? await Market(c, http, "chains").ConfigureAwait(false) : Catalogue(c).Rules.List(c.Q("keywords"), c.QBool("root"), c.QBool("disabled"), c.Int("size", 20), c.Int("page", 1))).ToDict()));

        async Task<Page<RuleChain>> Market(HttpContext c, IHttpClientFactory http, string kind)
        {
            var url = MarketUrl(config, c, kind);
            try
            {
                using var r = await http.CreateClient("marketplace").GetAsync(url, c.RequestAborted).ConfigureAwait(false);
                var body = await r.Content.ReadAsStringAsync(c.RequestAborted).ConfigureAwait(false);
                if (!r.IsSuccessStatusCode) throw new RuleGoException(body);
                var d = GoJson.Deserialize<MarketPage>(body);
                return new(d.Total, d.Page, d.Size, d.Items ?? []);
            }
            catch (HttpRequestException e) { throw new RuleGoException("marketplace: " + e.Message, e); }
        }
    }

    /// <summary>The marketplace's list URL for <paramref name="kind"/>, passing on the caller's search and paging.</summary>
    private static string MarketUrl(ServerConfig config, HttpContext c, string kind)
    {
        var query = new Dictionary<string, string?>
        {
            ["keywords"] = c.Q("keywords"),
            ["page"] = c.Int("page", 1).ToString(CultureInfo.InvariantCulture),
            ["size"] = c.Int("size", 20).ToString(CultureInfo.InvariantCulture),
            ["root"] = c.QBool("root")?.ToString().ToLowerInvariant(),
        };
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString($"{config.MarketplaceBaseUrl.TrimEnd('/')}/marketplace/{kind}", query.Where(p => p.Value is not null));
    }

    private sealed class MarketPage { public int Page { get; set; } public int Size { get; set; } public int Total { get; set; } public List<RuleChain>? Items { get; set; } }

    private static void MapRules(RouteGroupBuilder api, ServerConfig config, Func<HttpContext, Workspace> w)
    {
        api.MapGet("/rules", (HttpContext c) => Json(w(c).Rules.List(c.Q("keywords"), c.QBool("root"), c.QBool("disabled"), c.Int("size", 20), c.Int("page", 1)).ToDict()));
        api.MapGet("/rules/{id}/latest", (HttpContext c) => w(c).GetLatest() is { } d ? Raw(d) : Results.NotFound());
        api.MapGet("/rules/{id}", (HttpContext c, string id) => w(c).Rules.Get(id) is { } d ? Raw(d) : Results.NotFound());
        api.MapPost("/rules/{id}", async (HttpContext c, string id) => { w(c).SaveAndLoad(id, await c.Body().ConfigureAwait(false)); return Results.Ok(); });
        api.MapDelete("/rules/{id}", (HttpContext c, string id) => { w(c).Delete(id); return Results.Ok(); });
        api.MapPost("/rules/{id}/base", async (HttpContext c, string id) => { w(c).SaveBaseInfo(id, GoJson.Deserialize<RuleChainBaseInfo>(await c.Body().ConfigureAwait(false))); return Results.Ok(); });
        api.MapPost("/rules/{id}/config/{varType}", async (HttpContext c, string id, string varType) => { w(c).SaveConfiguration(id, varType, GoJson.Parse(await c.Body().ConfigureAwait(false))); return Results.Ok(); });
        api.MapPost("/rules/{id}/operate/{type}", (HttpContext c, string id, string type) =>
        {
            switch (type)
            {
                case "start": w(c).Deploy(id); break;
                case "stop": w(c).Undeploy(id); break;
                case "set-to-main": w(c).SetMain(id); break;
                default: return Bad("没有该操作类型:" + type);
            }
            return Results.Ok();
        });
        api.MapPost("/rules/{id}/execute/{msgType}", (HttpContext c, string id, string msgType) => Run(c, w(c), config, id, msgType, wait: true));
        api.MapPost("/rules/{id}/notify/{msgType}", (HttpContext c, string id, string msgType) => Run(c, w(c), config, id, msgType, wait: false));
    }

    private static async Task<IResult> Run(HttpContext c, Workspace ws, ServerConfig config, string target, string msgType, bool wait)
    {
        var parts = target.Split(':', 2);
        if (ws.Pool.Get(parts[0]) is not { } engine) return Bad($"chainId={parts[0]} not found error: rule chain not found");
        var md = RequestMetadata(c, ws, target, msgType);
        var type = c.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true ? DataTypes.Json : DataTypes.Text;
        var msg = RuleMsg.New(0, msgType, type, md, await c.Body().ConfigureAwait(false));
        if (c.Q("msgId") is { Length: > 0 } msgId) msg.Id = msgId;
        var opts = RunOptions(md, parts.Length > 1 ? parts[1] : null, config, ws);
        if (!wait) { engine.OnMsg(msg, [.. opts]); return Results.Ok(); }
        return await RunAndWaitAsync(c, engine, msg, opts).ConfigureAwait(false);
    }

    /// <summary>Target, type and user, then the query; headers too (never Authorization) when headersToMetadata=true.</summary>
    private static Metadata RequestMetadata(HttpContext c, Workspace ws, string target, string msgType)
    {
        var md = new Metadata { ["id"] = target, ["msgType"] = msgType, ["username"] = ws.Username };
        foreach (var (k, v) in c.Request.Query) md[k] = v.ToString();
        if (md["headersToMetadata"] != "true") return md;
        foreach (var (k, v) in c.Request.Headers)
            if (!k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) md[k] = v.ToString();
        return md;
    }

    /// <summary>A start node from "chain:node", debug mode from metadata, and run-log saving when configured.</summary>
    private static List<RuleContextOption> RunOptions(Metadata md, string? startNode, ServerConfig config, Workspace ws)
    {
        List<RuleContextOption> opts = [];
        if (startNode is not null) opts.Add(Options.StartNode(startNode));
        if (md[Keys.DebugMode] == Keys.ValueTrue || md["debugMode"] == "true") opts.Add(Options.DebugMode(true));
        if (config.SaveRunLog) opts.Add(Options.OnRuleChainCompleted((ctx, s) => ws.RunLogs.Save(ctx.RuleChain!.GetNodeId().Id, s)));
        return opts;
    }

    /// <summary>Runs until every branch ends; the response is all branch outputs (or errors) concatenated, 400 if any failed.</summary>
    private static async Task<IResult> RunAndWaitAsync(HttpContext c, IRuleEngine engine, RuleMsg msg, List<RuleContextOption> opts)
    {
        var gate = new Lock();
        var output = new StringBuilder();
        Exception? error = null;
        opts.Add(Options.WithContext(Context.FromToken(c.RequestAborted)));
        opts.Add(Options.OnEnd((_, m, err, _) => { lock (gate) { if (err is not null) error ??= err; output.Append(err?.Message ?? m.GetData()); } }));
        await engine.OnMsgAndWaitAsync(msg, [.. opts]).ConfigureAwait(false);
        return error is null ? Raw(output.ToString()) : Bad(output.ToString());
    }

    private static async Task DebugSocket(HttpContext c, Workspace ws, string chainId, string clientId)
    {
        using var socket = await c.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        // A slow viewer drops old events instead of holding up the engine.
        var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        ws.AddDebugObserver(chainId, clientId, m => queue.Writer.TryWrite(m));
        using var cts = c.StreamLifetime();
        var send = Task.Run(async () =>
        {
            try { await foreach (var m in queue.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false)) await socket.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        });
        try
        {
            var buffer = new byte[1024];
            while ((await socket.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false)).MessageType != WebSocketMessageType.Close) { }
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        finally
        {
            ws.RemoveDebugObserver(clientId);
            await cts.CancelAsync().ConfigureAwait(false);
            await send.ConfigureAwait(false);
        }
    }

    private static void MapMcp(WebApplication app, ServerConfig config, WorkspaceManager spaces)
    {
        McpToolset? Resolve(HttpContext c, string apiKey)
        {
            var user = config.GetUsernameByApiKey(apiKey) ?? (config.RequireAuth ? null : config.DefaultUsername);
            if (user is null) { c.Response.StatusCode = 401; return null; }
            if (spaces.Get(user)?.Mcp is { } m) return m;
            c.Response.StatusCode = 400;
            return null;
        }
        app.MapGet("/api/v1/mcp/{apiKey}/sse", (HttpContext c, string apiKey) => Resolve(c, apiKey)?.ServeSseAsync(c, $"/api/v1/mcp/{Uri.EscapeDataString(apiKey)}/message") ?? Task.CompletedTask);
        app.MapPost("/api/v1/mcp/{apiKey}/message", (HttpContext c, string apiKey) => Resolve(c, apiKey)?.PostMessageAsync(c) ?? Task.CompletedTask);
        app.MapPost("/api/v1/mcp/{apiKey}", (HttpContext c, string apiKey) => Resolve(c, apiKey)?.PostStreamableAsync(c) ?? Task.CompletedTask);
    }
}
