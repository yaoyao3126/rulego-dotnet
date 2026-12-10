using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using RuleGo.Components;
using RuleGo.Endpoints.Rest;
namespace RuleGo.Endpoints.WebSocket;

using Socket = System.Net.WebSockets.WebSocket;

/// <summary>Serializes writes to one socket.</summary>
internal sealed class WsSender(Socket socket) : ISender, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public WebSocketMessageType DefaultType { get; set; } = WebSocketMessageType.Text;
    public void Send(byte[] data) => Send(data, DefaultType);
    public void Send(byte[] data, WebSocketMessageType type) => SendAsync(data, type).GetAwaiter().GetResult();
    public async Task SendAsync(byte[] data, WebSocketMessageType type)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.SendAsync(data, type, true, cts.Token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
    public void Dispose() => socket.Abort();
}

internal static class WsReader
{
    /// <summary>One complete message, or null once the peer closes.</summary>
    /// <summary>How a socket's life ends: a protocol error, cancellation or disposal.</summary>
    public static bool IsClosed(Exception e) => e is WebSocketException or OperationCanceledException or ObjectDisposedException;

    public static async Task<(WebSocketMessageType Type, byte[] Data)?> ReadAsync(Socket s, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var r = await s.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return (r.MessageType, ms.ToArray());
        }
    }
    // gorilla/websocket numbering, exposed to chains as metadata.messageType.
    public static string TypeNumber(WebSocketMessageType t) => t == WebSocketMessageType.Binary ? "2" : "1";
}

/// <summary>A frame as a message: binary frames carry BINARY data, text frames JSON.</summary>
internal abstract class WsFrameMessage(byte[] body, WebSocketMessageType type, string from, Metadata md) : MessageBase
{
    private byte[] _body = body;
    public override byte[] Body() => _body;
    public override void SetBody(byte[] body) => _body = body;
    public override string From() => from;
    protected override RuleMsg CreateMsg() => RuleMsg.FromBytes(0, from, type == WebSocketMessageType.Binary ? DataTypes.Binary : DataTypes.Json, md, _body);
}

/// <summary>A frame received by the server endpoint, with the upgrade request's headers, route arguments and query.</summary>
internal sealed class WsRequest(byte[] body, WebSocketMessageType type, string from, HttpContext http, IReadOnlyDictionary<string, string> args, Metadata md)
    : WsFrameMessage(body, type, from, md)
{
    public override string GetHeader(string key) => http.Request.Headers[key].ToString();
    public override IEnumerable<KeyValuePair<string, string>> Headers() => http.Request.Headers.Select(h => KeyValuePair.Create(h.Key, h.Value.ToString()));
    public override string GetParam(string key) => RequestParams.Get(args, key, null, http.Request.Query);
}

/// <summary>A frame received by the client endpoint: no request, so parameters come from the message metadata.</summary>
internal sealed class WsClientRequest(byte[] body, WebSocketMessageType type, string from, Metadata md) : WsFrameMessage(body, type, from, md)
{
    public override string GetParam(string key) => GetMsg()!.Metadata.GetValue(key);
}

internal sealed class WsResponse(WsSender sender, WebSocketMessageType type, string from) : MessageBase
{
    public override string From() => from;
    public override void SetBody(byte[] body)
    {
        base.SetBody(body);
        try { sender.Send(body, type); } catch (Exception e) when (WsReader.IsClosed(e) || e is InvalidOperationException) { Error = e; }
    }
    public void Close() => sender.Dispose();
}

public sealed class WebSocketConfiguration
{
    [Squash] public RestConfiguration Rest { get; set; } = new() { Server = ":6334", AllowCors = true };
    [Field("Session Key", "会话寻址键，留空用 RemoteAddr。支持 ${} 表达式")] public object? SessionKey { get; set; }
    [JsonName("sessionTTL"), Field("Session TTL", "会话空闲超时(秒)，<=0 用默认 1800")] public int SessionTtl { get; set; }
}

public sealed class WebSocketEndpoint : EndpointBase, ISharedNode, ITargetSender, IComponentDef, ICategory, IConnectionStatus, IBorrower
{
    public const string TypeName = Keys.EndpointTypePrefix + "ws";
    private RestEndpoint _rest = new();
    private SessionKeyResolver _keys = new(null);
    private CancellationTokenSource _cts = new();

    public WebSocketConfiguration Config { get; } = new() { SessionTtl = 1800 };
    public SessionRegistry Sessions { get; } = new();
    public override string Type => TypeName;
    public override string Id => Config.Rest.Server;
    public override INode New() => new WebSocketEndpoint();
    public object? GetInstance() => this;
    bool IBorrower.IsBorrower => NodeUtils.IsNodePool(Config.Rest.Server);
    string IBorrower.RefTarget => Config.Rest.Server;
    public StatusInfo ConnectionStatus() => _rest.ConnectionStatus();
    /// <summary>Restarts the underlying HTTP server; upgrade routes stay registered.</summary>
    public Task RestartAsync() => _rest.RestartAsync();

    public ComponentForm Def() => new()
    {
        Desc = "WebSocket server endpoint: upgrades HTTP requests (GET) to WebSocket and processes incoming frames; shares HTTP server config (server/cert/cors/timeouts) with the rest endpoint",
        RouterForm = new() { From = new() { Path = new() { Name = "path", Type = "string", Label = "Path", Desc = "WebSocket upgrade path, e.g. /api/ws (method is fixed to GET)", Required = true } } },
    };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.SessionTtl <= 0) Config.SessionTtl = 1800;
        Logger = ruleConfig.Logger;
        _keys = new(Config.SessionKey);
        _rest = new();
        var c = configuration.Copy();
        c.TryAdd("server", Config.Rest.Server);
        _rest.Init(ruleConfig, c);
    }

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        router.Params = ["GET"];
        EnsureRouterId(router);
        RouterStorage[router.Id] = router;
        _rest.RegisterHandler("GET", router.FromPath, (http, a) => HandleAsync(router, http, a));
        return router.Id;
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        routerId = routerId.Trim();
        if (!RouterStorage.TryRemove(routerId, out var r) || r.IsDisabled) throw new RuleGoException($"router: {routerId} not found");
        r.Disable(true);
        _rest.UnregisterHandler("GET", r.FromPath);
    }

    public override async Task StartAsync()
    {
        OnEventHandler?.Invoke(EndpointEvents.InitServer, this);
        _cts = new();
        await _rest.StartAsync().ConfigureAwait(false);
        Sessions.StartSweeping(TimeSpan.FromSeconds(Config.SessionTtl), TimeSpan.FromSeconds(Config.SessionTtl / 2.0));
    }

    private bool OriginAllowed(HttpRequest r) => IsOriginAllowed(r.Headers.Origin.ToString(), r.Host.Value ?? "", Config.Rest.AllowCors);

    /// <summary>A browser may connect from the same host and port, or from anywhere when CORS is allowed.</summary>
    internal static bool IsOriginAllowed(string origin, string host, bool allowCors) =>
        origin.Length == 0 || allowCors || (Uri.TryCreate(origin, UriKind.Absolute, out var u) && u.Authority.Equals(host, StringComparison.OrdinalIgnoreCase));

    private async Task HandleAsync(Router router, HttpContext http, IReadOnlyDictionary<string, string> args)
    {
        if (Refusal(router, http) is { } status) { http.Response.StatusCode = status; return; }
        using var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var peer = new Peer(http, args, new WsSender(socket));
        var connect = peer.ExchangeFor([], WebSocketMessageType.Text);
        OnEventHandler?.Invoke(EndpointEvents.Connect, connect);
        var session = new Session($"{http.Connection.RemoteIpAddress}:{http.Connection.RemotePort}", peer.Sender);
        Sessions.Add(session);
        try { await ServeAsync(router, socket, peer, session, http.RequestAborted).ConfigureAwait(false); }
        finally
        {
            Sessions.Remove(session.Key);
            OnEventHandler?.Invoke(EndpointEvents.Disconnect, connect);
        }
    }

    /// <summary>The status that turns the request away: a disabled route, not an upgrade, or a foreign origin; null to accept.</summary>
    private int? Refusal(Router router, HttpContext http) =>
        router.IsDisabled ? 404 : !http.WebSockets.IsWebSocketRequest ? 400 : !OriginAllowed(http.Request) ? 403 : null;

    /// <summary>Routes each frame until the peer closes, the request aborts, the endpoint stops or the route is disabled.</summary>
    private async Task ServeAsync(Router router, Socket socket, Peer peer, Session session, CancellationToken aborted)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(aborted, _cts.Token);
        try
        {
            while (await WsReader.ReadAsync(socket, life.Token).ConfigureAwait(false) is { } frame && !router.IsDisabled)
                await OnFrameAsync(router, peer, session, frame, life.Token).ConfigureAwait(false);
            if (socket.State == WebSocketState.CloseReceived) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (WsReader.IsClosed(e)) { }
    }

    /// <summary>The first frame that yields a session key renames the session; a failing route is logged, not fatal.</summary>
    private async Task OnFrameAsync(Router router, Peer peer, Session session, (WebSocketMessageType Type, byte[] Data) frame, CancellationToken ct)
    {
        session.Touch();
        var ex = peer.ExchangeFor(frame.Data, frame.Type);
        if (!session.IsResolved && _keys.Resolve(ex.In.GetMsg()!, frame.Data) is { Length: > 0 } key) Sessions.Rekey(session, key);
        try { await DoProcessAsync(Context.FromToken(ct), router, ex).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { Logger?.Error($"ws endpoint handler err :{e}"); }
    }

    /// <summary>One accepted connection: each frame's exchange carries the route arguments and query as metadata.</summary>
    private sealed class Peer(HttpContext http, IReadOnlyDictionary<string, string> args, WsSender sender)
    {
        private readonly string _from = http.Request.Path.ToUriComponent() + http.Request.QueryString;
        public WsSender Sender => sender;

        public Exchange ExchangeFor(byte[] body, WebSocketMessageType type)
        {
            var md = new Metadata();
            foreach (var (k, v) in args) md[k] = v;
            foreach (var (k, v) in http.Request.Query) md[k] = v.Count > 1 ? GoJson.Serialize(v.ToList()) : v.ToString();
            md["messageType"] = WsReader.TypeNumber(type);
            return new(new WsRequest(body, type, _from, http, args, md), new WsResponse(sender, type, _from));
        }
    }

    public (int Sent, int Failed) SendToTarget(string target, byte[] data)
    {
        if (Sessions.Lookup(target).Count == 0) throw new RuleGoException($"no session matched target=\"{target}\"");
        return Sessions.Send(target, data);
    }

    public override void Destroy()
    {
        Sessions.StopSweeping();
        _cts.Cancel();
        foreach (var r in RouterStorage.Values) { try { _rest.UnregisterHandler("GET", r.FromPath); } catch (RuleGoException) { } }
        Sessions.Clear();
        _rest.Destroy();
        base.Destroy();
    }
}

public sealed class WebSocketClientConfiguration
{
    [Field("Server URL", "WebSocket server URL, format: ws://host:port/path or wss://host:port/path", Required = true)] public string Server { get; set; } = "";
    [Field("Headers", "Custom headers to send during connection")] public Dictionary<string, string>? Headers { get; set; }
    [Field("Reconnect Interval", "Reconnect interval in seconds, default 5, 0 means no reconnect")] public int ReconnectInterval { get; set; }
    [Field("Heartbeat Interval", "Heartbeat send interval in seconds, 0 means no heartbeat")] public int HeartbeatInterval { get; set; }
    [Field("Heartbeat Data", "Heartbeat packet content. Empty: send Ping frame. Non-empty: send custom text message")] public string HeartbeatData { get; set; } = "";
    [Field("Allow Text", "Allow receiving TextMessage, default true")] public bool AllowText { get; set; }
    [Field("Allow Binary", "Allow receiving BinaryMessage, default true")] public bool AllowBinary { get; set; }
}

public sealed class WebSocketClientEndpoint : EndpointBase, IComponentDef, ICategory, IConnectionStatus
{
    public const string TypeName = Keys.EndpointTypePrefix + "ws_client";
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private StatusInfo _status;
    private WsSender? _sender;

    public WebSocketClientConfiguration Config { get; } = new() { ReconnectInterval = 5, AllowText = true, AllowBinary = true };
    /// <summary>Adjusts handshake headers; throwing aborts the dial.</summary>
    public Action<Dictionary<string, string>>? OnDial { get; set; }
    /// <summary>Builds each heartbeat frame, replacing heartbeatData. Throwing stops the heartbeat.</summary>
    public Func<(byte[] Data, WebSocketMessageType Type)>? OnHeartbeat { get; set; }
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new WebSocketClientEndpoint();
    public StatusInfo ConnectionStatus() { lock (_lock) return _status; }
    private void SetStatus(NodeStatus s, string m = "") { lock (_lock) _status = new(s, m); }

    public ComponentForm Def() => new()
    {
        Desc = "WebSocket client endpoint for connecting to remote WebSocket servers",
        RouterForm = new() { From = new() { Path = new() { Name = "path", Type = "string", Label = "Path", Desc = "Route key only; no matching is performed — every received frame is delivered to all routers, e.g. default", Required = true } } },
    };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.ReconnectInterval <= 0) Config.ReconnectInterval = 5;
        Logger = ruleConfig.Logger;
    }

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        EnsureRouterId(router);
        if (!RouterStorage.TryAdd(router.Id, router)) throw new RuleGoException($"duplicate router {router.FromPath}");
        return router.Id;
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        if (!RouterStorage.TryRemove(routerId, out _)) throw new RuleGoException($"router: {routerId} not found");
    }

    /// <summary>A heartbeat with a payload of its own, sent by <see cref="HeartbeatAsync"/> rather than as protocol pings.</summary>
    private bool CustomHeartbeat => Config.HeartbeatData.Length > 0 || OnHeartbeat is not null;

    /// <summary>The configured headers, after OnDial has had its say.</summary>
    private Dictionary<string, string> DialHeaders()
    {
        var headers = new Dictionary<string, string>(Config.Headers ?? []);
        try { OnDial?.Invoke(headers); }
        catch (Exception e) { throw new RuleGoException($"ws client OnDial callback failed: {e.Message}", e); }
        return headers;
    }

    public override async Task StartAsync()
    {
        var ws = new ClientWebSocket();
        foreach (var (k, v) in DialHeaders()) ws.Options.SetRequestHeader(k, v);
        // The runtime sends protocol pings itself when no custom heartbeat payload is configured.
        if (Config.HeartbeatInterval > 0 && !CustomHeartbeat) ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(Config.HeartbeatInterval);
        try { await ws.ConnectAsync(new Uri(Config.Server), _cts.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or UriFormatException or ArgumentException or HttpRequestException)
        {
            ws.Dispose();
            SetStatus(NodeStatus.Reconnecting, e.Message);
            throw new RuleGoException($"ws client connect to {Config.Server} failed: {e.Message}", e);
        }
        var sender = _sender = new WsSender(ws);
        SetStatus(NodeStatus.Connected);
        Logger?.Info($"ws client connected to {Config.Server}");
        OnEventHandler?.Invoke(EndpointEvents.Connect, ws);
        _ = ReadLoopAsync(ws, sender);
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, WsSender sender)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        if (Config.HeartbeatInterval > 0 && CustomHeartbeat) _ = HeartbeatAsync(sender, life.Token);
        try
        {
            while (await WsReader.ReadAsync(ws, life.Token).ConfigureAwait(false) is { } f)
                if (Accepts(f.Type)) await RouteAsync(f.Type, f.Data, sender).ConfigureAwait(false);
        }
        catch (Exception e) when (WsReader.IsClosed(e)) { if (!_cts.IsCancellationRequested) Logger?.Warn($"ws client read error: {e.Message}"); }
        finally { await life.CancelAsync().ConfigureAwait(false); ws.Dispose(); _sender = null; }
        if (_cts.IsCancellationRequested) return;
        SetStatus(NodeStatus.Reconnecting, "connection lost");
        OnEventHandler?.Invoke(EndpointEvents.Disconnect);
        await ReconnectAsync().ConfigureAwait(false);
    }

    private bool Accepts(WebSocketMessageType type) => type == WebSocketMessageType.Binary ? Config.AllowBinary : Config.AllowText;

    /// <summary>Every router sees the frame, each with its own exchange; a failing router is logged.</summary>
    private async Task RouteAsync(WebSocketMessageType type, byte[] data, WsSender sender)
    {
        foreach (var r in RouterStorage.Values)
        {
            var ex = new Exchange(new WsClientRequest(data, type, Config.Server, new Metadata { ["messageType"] = WsReader.TypeNumber(type) }), new WsResponse(sender, type, Config.Server));
            try { await DoProcessAsync(Context.Background, r, ex).ConfigureAwait(false); }
            catch (Exception e) { Logger?.Error($"ws client handler err :{e}"); }
        }
    }

    /// <summary>Redials every ReconnectInterval seconds until connected or destroyed.</summary>
    private async Task ReconnectAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Config.ReconnectInterval), _cts.Token).ConfigureAwait(false); await StartAsync().ConfigureAwait(false); return; }
            catch (OperationCanceledException) { return; }
            catch (RuleGoException e) { Logger?.Warn($"ws client reconnect failed: {e.Message}"); }
        }
    }

    private async Task HeartbeatAsync(WsSender sender, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Config.HeartbeatInterval));
        var data = Encoding.UTF8.GetBytes(Config.HeartbeatData);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var (frame, type) = OnHeartbeat is { } build ? build() : (data, WebSocketMessageType.Text);
                await sender.SendAsync(frame, type).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Logger?.Warn($"ws client heartbeat stopped: {e.Message}"); }
    }

    public void Send(byte[] data) => (_sender ?? throw new RuleGoException("not connected")).Send(data, WebSocketMessageType.Text);
    public void SendBinary(byte[] data) => (_sender ?? throw new RuleGoException("not connected")).Send(data, WebSocketMessageType.Binary);

    public override void Destroy()
    {
        _cts.Cancel();
        SetStatus(NodeStatus.Disconnected);
        _sender?.Dispose();
        base.Destroy();
    }
}
