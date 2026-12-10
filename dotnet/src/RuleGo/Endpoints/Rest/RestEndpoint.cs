using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RuleGo.Components;
namespace RuleGo.Endpoints.Rest;

public sealed class RestConfiguration
{
    [Field("Server", "HTTP server address and port to bind to, e.g. :8080, 0.0.0.0:9090", Required = true, Ref = "primary")] public string Server { get; set; } = "";
    [Field("Cert File", "SSL/TLS certificate file path; provide together with certKeyFile to enable HTTPS", Ref = "shared")] public string CertFile { get; set; } = "";
    [Field("Cert Key File", "SSL/TLS private key file path; provide together with certFile to enable HTTPS", Ref = "shared")] public string CertKeyFile { get; set; } = "";
    [Field("Allow CORS", "Enable Cross-Origin Resource Sharing for browser access")] public bool AllowCors { get; set; }
    [Field("Read Timeout", "Max duration in seconds for reading the entire request, default 10")] public int ReadTimeout { get; set; }
    [Field("Write Timeout", "Max duration in seconds for writing the response, default 10")] public int WriteTimeout { get; set; }
    [Field("Idle Timeout", "Max duration in seconds to wait for the next keep-alive request, default 60")] public int IdleTimeout { get; set; }
    [Field("Disable Keepalive", "Disable HTTP keep-alive connections, each request uses a new connection")] public bool DisableKeepalive { get; set; }
}

public sealed class RestRequestMessage(HttpContext http, IReadOnlyDictionary<string, string> routeArgs, byte[] body, Metadata metadata) : MessageBase
{
    private byte[] _body = body;
    private Dictionary<string, string>? _form;
    public HttpContext HttpContext => http;
    public override byte[] Body() => _body;
    public override void SetBody(byte[] body) => _body = body;
    public override string From() => http.Request.Path.ToUriComponent() + http.Request.QueryString;
    public override string GetHeader(string key) => http.Request.Headers[key].ToString();
    public override IEnumerable<KeyValuePair<string, string>> Headers() => http.Request.Headers.Select(h => KeyValuePair.Create(h.Key, h.Value.FirstOrDefault() ?? ""));
    public override void SetHeader(string key, string value) => http.Request.Headers[key] = value;
    public override void AddHeader(string key, string value) => http.Request.Headers.Append(key, value);
    public override void DelHeader(string key) => http.Request.Headers.Remove(key);

    public override string GetParam(string key) => RequestParams.Get(routeArgs, key, Form(), http.Request.Query);

    /// <summary>The url-encoded body's fields, parsed once; null for any other content type.</summary>
    private Dictionary<string, string>? Form()
    {
        if (http.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true) return null;
        return _form ??= Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(Encoding.UTF8.GetString(_body)).ToDictionary(p => p.Key, p => p.Value.FirstOrDefault() ?? "");
    }

    protected override RuleMsg CreateMsg()
    {
        if (HttpMethods.IsGet(http.Request.Method))
            return RuleMsg.New(0, From(), DataTypes.Json, metadata, GoJson.Serialize(http.Request.Query.ToDictionary(q => q.Key, q => (object?)q.Value.ToList())));
        var json = http.Request.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true;
        return RuleMsg.FromBytes(0, From(), json ? DataTypes.Json : DataTypes.Text, metadata, _body);
    }
}

/// <summary>Go's lookup after a router match: the path argument when non-empty, else Request.FormValue (url-encoded body, then query; first value).</summary>
internal static class RequestParams
{
    public static string Get(IReadOnlyDictionary<string, string> routeArgs, string key, IReadOnlyDictionary<string, string>? form, IQueryCollection query)
    {
        if (routeArgs.TryGetValue(key, out var v) && v.Length > 0) return v;
        if (form is not null && form.TryGetValue(key, out v)) return v;
        return query[key].FirstOrDefault() ?? "";
    }
}

/// <summary>Writes through the response pipe. Safe to call after the request ended: late writes are dropped.</summary>
public sealed class RestResponseMessage(HttpContext http) : MessageBase
{
    private readonly Lock _lock = new();
    private bool _closed;
    public HttpContext HttpContext => http;
    public override string From() => http.Request.Path.ToUriComponent() + http.Request.QueryString;
    public override string GetParam(string key) => http.Request.Query[key].FirstOrDefault() ?? "";

    private void Use(Action<HttpResponse> action)
    {
        lock (_lock)
        {
            if (_closed) return;
            try { action(http.Response); }
            catch (Exception e) when (e is InvalidOperationException or IOException or ObjectDisposedException) { Error = e; }
        }
    }

    private string Read(Func<HttpResponse, string> f) { lock (_lock) return _closed ? "" : f(http.Response); }
    public override string GetHeader(string key) => Read(r => r.Headers[key].ToString());
    public override void SetHeader(string key, string value) => Use(r => { if (!r.HasStarted) r.Headers[key] = value; });
    public override void AddHeader(string key, string value) => Use(r => { if (!r.HasStarted) r.Headers.Append(key, value); });
    public override void DelHeader(string key) => Use(r => { if (!r.HasStarted) r.Headers.Remove(key); });
    /// <summary>The first status wins, and writing a body fixes it.</summary>
    public override void SetStatusCode(int statusCode) => Use(r =>
    {
        if (r.HasStarted || _statusFixed) return;
        r.StatusCode = statusCode;
        _statusFixed = true;
    });

    private bool _statusFixed;

    public override void SetBody(byte[] body)
    {
        BodyBytes = body;
        if (body.Length > 0) Use(r => { _statusFixed = true; System.Buffers.BuffersExtensions.Write(r.BodyWriter, body); });
    }

    public override void Flush() => Use(r => r.BodyWriter.FlushAsync(http.RequestAborted).AsTask().GetAwaiter().GetResult());
    internal void Close() { lock (_lock) _closed = true; }
}

public sealed partial class RestEndpoint : EndpointBase, IHttpEndpoint, ISharedNode, IComponentDef, ICategory, IConnectionStatus, IBorrower
{
    public const string TypeName = Keys.EndpointTypePrefix + "http";

    private readonly SharedNode<RestEndpoint> _shared = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Method, string Path), RouteHandler> _extra = [];
    private string _resourceMapping = "";
    private volatile RouteTable _table = new();
    private WebApplication? _app;
    private Config _ruleConfig = new();

    public RestConfiguration Config { get; } = new() { Server = ":6333", ReadTimeout = 10, WriteTimeout = 10, IdleTimeout = 60 };
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new RestEndpoint();
    public bool Started { get; private set; }
    /// <summary>Set when an outer ASP.NET Core application owns the socket and forwards requests to <see cref="TryHandleAsync"/>.</summary>
    public bool Hosted { get; set; }
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Server;

    public ComponentForm Def() => new()
    {
        Desc = "HTTP/REST server endpoint for receiving and processing HTTP requests",
        RouterForm = new()
        {
            From = new()
            {
                Path = new()
                {
                    Name = "path", Type = "string", Label = "Path", Required = true,
                    Desc = "HTTP route path pattern; supports {param} (e.g. /api/device/{deviceId}) and *filepath catch-all. HTTP method is set via router params, not here",
                },
            },
        },
    };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _ruleConfig = ruleConfig;
        Logger = ruleConfig.Logger;
        if (Config.AllowCors) AddInterceptors((_, e) => { e.Out.SetHeader("Access-Control-Allow-Origin", "*"); return true; });
        _shared.Init(ruleConfig, Type, Config.Server, false, () => this, e => e.StopServer());
        _shared.BindChain(configuration, register: false);
    }

    private RestEndpoint Owner => _shared.IsBorrower ? _shared.Get() : this;
    public object? GetInstance() => Owner;
    public StatusInfo ConnectionStatus() => _shared.IsBorrower ? _shared.ConnectionStatus() : Started ? new(NodeStatus.Connected) : default;

    [GeneratedRegex("{([a-zA-Z_][a-zA-Z0-9_]*)}")] private static partial Regex BraceParam { get; }
    internal static string ConvertPath(string path) => BraceParam.Replace(path.Trim(), ":$1");
    public static string RouterKey(string method, string path) => method + ":" + path;

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        if (args.Length == 0) throw new RuleGoException("need to specify HTTP method");
        AddRoute(Str.ToString(args[0]).ToUpperInvariant(), router);
        return router.Id;
    }

    private void AddRoute(string method, Router router)
    {
        if (router.Err is { } err) throw err;
        if (router.Id.Length == 0) router.Id = RouterKey(method, router.FromPath.Trim());
        router.Params = [method];
        RouterStorage[router.Id] = router;
        if (_shared.IsBorrower) { Owner.AddBorrowed(method, router); return; }
        try { Rebuild(); }
        catch (RuleGoException e)
        {
            RouterStorage.TryRemove(router.Id, out _);
            Rebuild();
            throw new RuleGoException($"addRouter err :{e.Message}", e);
        }
    }

    /// <summary>
    /// Routes of chains that borrow this server, keyed by what they match: router ids are only unique within a chain.
    /// A chain being redeployed replaces its own route.
    /// </summary>
    private readonly ConcurrentDictionary<(string Method, string Path), Router> _borrowed = new();

    private void AddBorrowed(string method, Router router)
    {
        var key = (method, ConvertPath(router.FromPath));
        _borrowed.TryGetValue(key, out var previous);
        if (previous is { IsDisabled: false } && previous.Id != router.Id) throw new RuleGoException($"addRouter err :a handle is already registered for path '{key.Item2}'");
        _borrowed[key] = router;
        try { Rebuild(); }
        catch (RuleGoException e)
        {
            if (previous is null) _borrowed.TryRemove(key, out _); else _borrowed[key] = previous;
            Rebuild();
            throw new RuleGoException($"addRouter err :{e.Message}", e);
        }
    }

    private void RemoveBorrowed(Router router)
    {
        foreach (var e in _borrowed) if (ReferenceEquals(e.Value, router)) _borrowed.TryRemove(e);
        Rebuild();
    }

    public IHttpEndpoint Map(string method, params Router[] routers) { foreach (var r in routers) AddRoute(method.ToUpperInvariant(), r); return this; }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        routerId = routerId.Trim();
        if (!RouterStorage.TryGetValue(routerId, out var r) || r.IsDisabled) throw new RuleGoException($"router: {routerId} not found");
        r.Disable(true);
        RouterStorage.TryRemove(KeyValuePair.Create(routerId, r));
        if (_shared.IsBorrower) { try { Owner.RemoveBorrowed(r); } catch (RuleGoException) { } }
        else Rebuild();
    }

    public void RegisterHandler(string method, string path, Func<HttpContext, IReadOnlyDictionary<string, string>, Task> handler)
    {
        var o = Owner;
        lock (o._lock) o._extra[(method.ToUpperInvariant(), ConvertPath(path))] = (h, a) => handler(h, a);
        o.Rebuild();
    }

    public void UnregisterHandler(string method, string path)
    {
        var o = Owner;
        lock (o._lock) o._extra.Remove((method.ToUpperInvariant(), ConvertPath(path)));
        o.Rebuild();
    }

    /// <summary>Maps "/url/*filepath=/dir,/other=/dir2".</summary>
    public IHttpEndpoint RegisterStaticFiles(string resourceMapping)
    {
        var o = Owner;
        o._resourceMapping = resourceMapping;
        o.Rebuild();
        return this;
    }

    private void Rebuild()
    {
        lock (_lock)
        {
            var t = new RouteTable();
            foreach (var ((method, path), handler) in _extra) t.Add(method, path, handler);
            AddRouters(t);
            AddStaticFiles(t);
            _table = t;
        }
    }

    /// <summary>Enabled routers, own and borrowed; a handler registered directly for the same method and path wins.</summary>
    private void AddRouters(RouteTable t)
    {
        foreach (var r in RouterStorage.Values.Concat(_borrowed.Values).Where(r => !r.IsDisabled))
        {
            var (method, path) = (Method(r), ConvertPath(r.FromPath));
            if (!_extra.ContainsKey((method, path))) t.Add(method, path, (h, a) => HandleAsync(r, h, a));
        }
    }

    /// <summary>A router's HTTP method is its first parameter, GET by default.</summary>
    private static string Method(Router r) => r.Params is [{ } m, ..] ? Str.ToString(m).ToUpperInvariant() : "GET";

    /// <summary>Each "url=dir" mapping serves dir under url; a bad mapping is logged and skipped.</summary>
    private void AddStaticFiles(RouteTable t)
    {
        foreach (var item in _resourceMapping.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item.Split('=') is not [var url, var dir]) continue;
            try { t.Add("GET", StaticBase(url) + "/*filepath", (h, a) => ServeFile(h, dir.Trim(), a["filepath"])); }
            catch (RuleGoException e) { Logger?.Error($"register static files {url}: {e.Message}"); }
        }
    }

    /// <summary>The url without a trailing "/*filepath" or slash.</summary>
    private static string StaticBase(string url)
    {
        var basePath = url.Trim();
        if (basePath.EndsWith("/*filepath", StringComparison.Ordinal)) basePath = basePath[..^"/*filepath".Length];
        return basePath.TrimEnd('/');
    }

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static async Task ServeFile(HttpContext http, string dir, string relative)
    {
        var root = Path.GetFullPath(dir);
        var full = Path.GetFullPath(Path.Join(root, relative));
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) { http.Response.StatusCode = 404; return; }
        if (Directory.Exists(full)) full = Path.Combine(full, "index.html");
        if (!File.Exists(full)) { http.Response.StatusCode = 404; return; }
        http.Response.ContentType = ContentTypes.TryGetContentType(full, out var ct) ? ct : "application/octet-stream";
        await http.Response.SendFileAsync(full, http.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleAsync(Router router, HttpContext http, IReadOnlyDictionary<string, string> args)
    {
        if (router.IsDisabled) { http.Response.StatusCode = 404; return; }
        var metadata = new Metadata();
        foreach (var (k, v) in args) metadata[k] = v;
        foreach (var (k, v) in http.Request.Query) metadata[k] = v.Count > 1 ? GoJson.Serialize(v.ToList()) : v.ToString();
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
        var response = new RestResponseMessage(http);
        var exchange = new Exchange(new RestRequestMessage(http, args, buffer.ToArray(), metadata), response);
        var wait = router.FromFlow?.ToFlow?.IsWait ?? false;
        try { await DoProcessAsync(wait ? Context.FromToken(http.RequestAborted) : Context.Background, router, exchange).ConfigureAwait(false); }
        catch (Exception e)
        {
            Logger?.Error($"http endpoint handler err :{e}");
            if (!http.Response.HasStarted) http.Response.StatusCode = 500;
        }
        finally { response.Close(); }
    }

    private volatile RequestDelegate? _globalOptions;

    /// <summary>
    /// Go's GlobalOPTIONS: handles OPTIONS requests to a path that has routes for other methods but none for OPTIONS.
    /// It replaces the default CORS preflight answer and survives route changes.
    /// </summary>
    public RestEndpoint GlobalOptions(RequestDelegate? handler) { _globalOptions = handler; return this; }

    /// <summary>Runs a matching route. Returns false when nothing matches, leaving the response untouched.</summary>
    public async Task<bool> TryHandleAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "/";
        if (IsDefaultPreflight(http.Request))
        {
            AllowAnyCors(http.Response);
            return true;
        }
        var (handler, args, allowed) = _table.Match(http.Request.Method, path);
        if (handler is not null) await handler(http, args).ConfigureAwait(false);
        else if (allowed.Length > 0) await OtherMethodsAsync(http, allowed).ConfigureAwait(false);
        else return RedirectSlash(http, path);
        return true;
    }

    /// <summary>A CORS preflight, answered for every path when CORS is allowed and no GlobalOptions handler is set.</summary>
    private bool IsDefaultPreflight(HttpRequest r) =>
        _globalOptions is null && Config.AllowCors && HttpMethods.IsOptions(r.Method) && r.Headers.ContainsKey("Access-Control-Request-Method");

    private static void AllowAnyCors(HttpResponse r)
    {
        foreach (var h in (string[])["Methods", "Headers", "Origin"]) r.Headers["Access-Control-Allow-" + h] = "*";
        r.StatusCode = 204;
    }

    /// <summary>The path has routes for other methods: Allow lists them; OPTIONS goes to GlobalOptions or gets 204, anything else 405.</summary>
    private async Task OtherMethodsAsync(HttpContext http, string[] allowed)
    {
        http.Response.Headers.Allow = string.Join(", ", allowed);
        var options = HttpMethods.IsOptions(http.Request.Method);
        if (options && _globalOptions is { } custom) await custom(http).ConfigureAwait(false);
        else http.Response.StatusCode = options ? 204 : 405;
    }

    /// <summary>Same redirect httprouter performs for a missing or extra trailing slash; false when neither form has a route.</summary>
    private bool RedirectSlash(HttpContext http, string path)
    {
        if (path == "/") return false;
        var alt = path.EndsWith('/') ? path[..^1] : path + "/";
        if (_table.Match(http.Request.Method, alt).Handler is null) return false;
        http.Response.Redirect(alt + http.Request.QueryString, permanent: true, preserveMethod: !HttpMethods.IsGet(http.Request.Method));
        return true;
    }

    public override async Task StartAsync()
    {
        if (!_shared.IsInit) _shared.Init(_ruleConfig, Type, Config.Server, false, () => this, e => e.StopServer());
        var owner = _shared.IsBorrower ? _shared.Get() : this;
        if (!ReferenceEquals(owner, this)) { await owner.StartAsync().ConfigureAwait(false); return; }
        _shared.Get();
        if (Started) return;
        if (!Hosted) await StartKestrelAsync().ConfigureAwait(false);
        Started = true;
        OnEventHandler?.Invoke(EndpointEvents.InitServer, this);
        Logger?.Info($"started rest server on {Config.Server}");
    }

    /// <summary>
    /// Go's Restart: stops and starts the HTTP server. Routes, static files and handlers registered with
    /// <see cref="RegisterHandler"/> (such as WebSocket upgrades) are kept. A borrower only re-applies its
    /// routes to the shared server, never restarting it under the other users' connections.
    /// </summary>
    public async Task RestartAsync()
    {
        if (_shared.IsBorrower) { Owner.Rebuild(); return; }
        StopServer();
        await StartAsync().ConfigureAwait(false);
    }

    private async Task StartKestrelAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(Config.IdleTimeout > 0 ? Config.IdleTimeout : 60);
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(Config.ReadTimeout > 0 ? Config.ReadTimeout : 10);
            var (host, port) = ParseAddress(Config.Server);
            void Tls(ListenOptions l)
            {
                if (Config.CertFile.Length > 0 && Config.CertKeyFile.Length > 0)
                    l.UseHttps(Certificates.LoadPem(Config.CertFile, Config.CertKeyFile));
            }
            if (host is null) k.ListenAnyIP(port, Tls); else k.Listen(host, port, Tls);
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async http =>
        {
            if (Config.DisableKeepalive) http.Response.Headers.Connection = "close";
            if (!await TryHandleAsync(http).ConfigureAwait(false)) { http.Response.StatusCode = 404; await http.Response.WriteAsync("404 page not found\n").ConfigureAwait(false); }
        });
        try { await app.StartAsync().ConfigureAwait(false); }
        catch (Exception e)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw new RuleGoException($"listen tcp {Config.Server}: {e.Message}", e);
        }
        _app = app;
    }

    public static (IPAddress? Host, int Port) ParseAddress(string server)
    {
        var i = server.LastIndexOf(':');
        var host = i > 0 ? server[..i].Trim('[', ']') : "";
        if (!int.TryParse(server.AsSpan(i + 1), out var port)) throw new RuleGoException($"listen tcp: address {server}: missing port in address");
        if (host is "" or "0.0.0.0" or "::") return (null, port);
        if (host == "localhost") return (IPAddress.Loopback, port);
        return (IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host)[0], port);
    }

    private void StopServer()
    {
        var app = Interlocked.Exchange(ref _app, null);
        var was = Started;
        Started = false;
        if (app is not null)
        {
            Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await app.StopAsync(cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
                await app.DisposeAsync().ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        if (was) OnEventHandler?.Invoke(EndpointEvents.CompletedServer, (object?)null);
    }

    public override void Destroy()
    {
        if (_shared.IsBorrower)
        {
            try
            {
                var o = Owner;
                foreach (var r in RouterStorage.Values) o.RemoveBorrowed(r);
                o.Rebuild();
            }
            catch (RuleGoException) { }
        }
        else
        {
            _shared.Close();
            StopServer();
        }
        base.Destroy();
        lock (_lock) _extra.Clear();
        _table = new();
    }
}
