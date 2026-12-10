using System.Net.Sockets;
using System.Net.WebSockets;
using RuleGo.Endpoints.Net;
using RuleGo.Endpoints.WebSocket;
namespace RuleGo.Components.External;

/// <summary>Sends to a client session of a server endpoint referenced by ref://.</summary>
internal static class EndpointPush
{
    /// <summary>Returns false when the reference is not addressable, so the caller may fall back to a plain connection.</summary>
    public static bool Try(IRuleContext ctx, RuleMsg msg, TargetResolver resolver, INodePool? pool, string id, byte[] data, ILogger? logger)
    {
        var target = resolver.Resolve(ctx, msg);
        // An expression that resolves to nothing must not turn into a broadcast.
        if (target.Length == 0 && !resolver.IsEmpty && resolver.Literal != "*") { ctx.TellFailure(msg, new RuleGoException($"target \"{resolver.Literal}\" resolved to empty")); return true; }
        int sent, failed;
        try { (sent, failed) = Addressing.SendToRefTarget(ctx, pool, id, target, data); }
        catch (RuleGoException e) when (Errors.Is(e, Addressing.NotTargetSender)) { return false; }
        catch (RuleGoException e) { ctx.TellFailure(msg, e); return true; }
        if (sent == 0) { ctx.TellFailure(msg, new RuleGoException($"ref://{id} delivered 0 targets")); return true; }
        if (failed > 0) logger?.Error($"partial delivery: {failed}/{sent + failed} failed for target=\"{target}\"");
        ctx.TellSuccess(msg);
        return true;
    }
}

public sealed class NetNodeConfiguration
{
    [Field("Protocol", "Network protocol: tcp, udp, default is tcp", Ref = "shared")] public string Protocol { get; set; } = "";
    [Field("Server", "Server address, format: host:port", Required = true, Ref = "primary")] public string Server { get; set; } = "";
    [Field("Connect Timeout (s)", "Connection timeout in seconds", Ref = "shared")] public int ConnectTimeout { get; set; }
    [Field("Heartbeat Interval (s)", "Heartbeat interval in seconds", Ref = "shared")] public int HeartbeatInterval { get; set; }
    [Field("Target", "Addressing target when server is ref://. Supports ${metadata.xxx}; IP/deviceId/* (broadcast)")] public string Target { get; set; } = "";
}

public sealed class NetNode : NodeBase, ISharedNode, IDesc, IConnectionStatus, IBorrower
{
    private readonly SharedNode<Socket> _shared = new();
    private readonly Lock _writeLock = new();
    private TargetResolver _target = new("");
    private Timer? _heartbeat;
    private Config _rule = new();
    private volatile bool _closed, _lost;

    public NetNodeConfiguration Config { get; } = new() { Protocol = "tcp", ConnectTimeout = 60, HeartbeatInterval = 60 };
    public override string Type => "net";
    public override INode New() => new NetNode();
    public string Desc => "Network protocol communication (TCP, UDP, Unix sockets etc.) with heartbeat and auto-reconnection. Binary data sent raw, text/JSON appends newline. Routes to Success/Failure";
    public object? GetInstance() => _shared.Get();
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Server;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        _rule = ruleConfig;
        Maps.Decode(configuration, Config);
        if (Config.Protocol.Length == 0) Config.Protocol = "tcp";
        if (Config.ConnectTimeout <= 0) Config.ConnectTimeout = 60;
        if (Config.HeartbeatInterval < 0) Config.HeartbeatInterval = 60;
        _target = new(Config.Target);
        _shared.Init(ruleConfig, Type, Config.Server, ruleConfig.NodeClientInitNow, Connect, s => s.Dispose());
        _shared.BindChain(configuration);
    }

    private Socket Connect()
    {
        try
        {
            var ep = NetEndpointBase.Resolve(Config.Protocol, Config.Server, listen: false);
            var s = NetEndpointBase.CreateSocket(Config.Protocol, ep);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Config.ConnectTimeout));
            try { s.ConnectAsync(ep, cts.Token).AsTask().GetAwaiter().GetResult(); } catch { s.Dispose(); throw; }
            _lost = false;
            ScheduleHeartbeat(Config.HeartbeatInterval);
            return s;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { throw new RuleGoException($"dial {Config.Protocol} {Config.Server}: {e.Message}", e); }
    }

    private void ScheduleHeartbeat(int seconds)
    {
        if (Config.HeartbeatInterval <= 0 || _closed) return;
        _heartbeat ??= new Timer(_ => Ping());
        try { _heartbeat.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    private void Ping()
    {
        if (_closed || _shared.IsBorrower) return;
        try
        {
            if (!_lost && _shared.Instance is { } s) { Write(s, "ping\n"u8.ToArray()); ScheduleHeartbeat(Config.HeartbeatInterval); return; }
        }
        catch (SocketException e) { _rule.Logger?.Warn($"Ping failed: {e.Message}"); MarkLost(); }
        Reconnect();
    }

    private void MarkLost() { _lost = true; _shared.SetStatus(NodeStatus.Reconnecting, "connection lost"); }

    private bool Reconnect()
    {
        if (_closed) return false;
        var old = _shared.Instance;
        try
        {
            var s = Connect();
            if (_closed) { s.Dispose(); return false; }
            _shared.Refresh(s);
            old?.Dispose();
            return true;
        }
        catch (RuleGoException) { ScheduleHeartbeat(5); return false; }
    }

    private void Write(Socket s, byte[] data)
    {
        lock (_writeLock) for (var sent = 0; sent < data.Length;) sent += s.Send(data.AsSpan(sent));
    }

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        var data = Frame(msg);
        if (_shared.IsBorrower && EndpointPush.Try(ctx, msg, _target, _rule.NodePool, _shared.InstanceId, data, _rule.Logger)) return;
        if (TrySend(data) is { } error) ctx.TellFailure(msg, error);
        else ctx.TellSuccess(msg);
    }

    /// <summary>Binary goes as is; anything else is one line.</summary>
    private static byte[] Frame(RuleMsg msg) => msg.DataType == DataTypes.Binary ? msg.GetBytes() : [.. msg.GetBytes(), (byte)'\n'];

    /// <summary>Writes <paramref name="data"/>; null on success, else why it failed.</summary>
    private RuleGoException? TrySend(byte[] data)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                SendOnce(data);
                return null;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (!_shared.IsBorrower) MarkLost();
                if (!RetryAfterReconnect(attempt)) return new RuleGoException(e.Message, e);
            }
            catch (RuleGoException e) { return e; }
        }
    }

    private void SendOnce(byte[] data)
    {
        Write(_shared.Get(), data);
        if (!_shared.IsBorrower) ScheduleHeartbeat(Config.HeartbeatInterval);
    }

    /// <summary>One immediate reconnect hides a server restart from the chain; a borrower leaves reconnecting to the owner.</summary>
    private bool RetryAfterReconnect(int attempt) => attempt == 0 && !_shared.IsBorrower && Reconnect();

    public override void Destroy()
    {
        _closed = true;
        _heartbeat?.Dispose();
        _shared.Close();
    }
}

public sealed class WsNodeConfiguration
{
    [Field("Server", "ws://host:port 拨号发送；或 ref:// 指向 endpoint/ws 寻址推送", Required = true, Ref = "primary")] public string Server { get; set; } = "";
    [Field("Target", "仅 ref:// 时生效。IP/deviceId/* (broadcast); supports ${metadata.xxx}")] public string Target { get; set; } = "";
    [Field("Headers", "Handshake HTTP headers, e.g. Authorization", Ref = "shared")] public Dictionary<string, string>? Headers { get; set; }
    [Field("Subprotocol", "Sec-WebSocket-Protocol, e.g. mqtt / ocpp1.6. Leave empty to skip", Ref = "shared")] public string Subprotocol { get; set; } = "";
    [Field("Connect Timeout (s)", "Dial handshake timeout in seconds, 0=default", Ref = "shared")] public int ConnectTimeout { get; set; }
    [Field("Skip TLS Verify", "Set to true to skip HTTPS certificate verification", Ref = "shared")] public bool InsecureSkipVerify { get; set; }
    [Field("Message Type", "text or binary (default text)")] public string MessageType { get; set; } = "";
    [Field("Heartbeat Interval (s)", "Heartbeat interval in seconds. 0=disable heartbeat and reconnect", Ref = "shared")] public int HeartbeatInterval { get; set; }
}

public sealed class WsNode : NodeBase, ISharedNode, IDesc, ICategory, IConnectionStatus, IBorrower
{
    internal sealed class Connection(ClientWebSocket ws) : IDisposable
    {
        public WsSender Sender { get; } = new(ws);
        public ClientWebSocket Socket => ws;
        public void Dispose() => ws.Dispose();
    }

    private readonly SharedNode<Connection> _shared = new();
    private TargetResolver _target = new("");
    private Config _rule = new();
    private volatile bool _closed;

    public WsNodeConfiguration Config { get; } = new() { MessageType = "text", HeartbeatInterval = 60 };
    public override string Type => "ws";
    public override INode New() => new WsNode();
    public string Category => "external";
    public string Desc => "WebSocket client: dial ws://server to send, or ref:// endpoint/ws to push by target (IP/deviceId/*). Routes to Success/Failure.";
    public object? GetInstance() => _shared.Get();
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Server;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        _rule = ruleConfig;
        Maps.Decode(configuration, Config);
        if (Config.MessageType.Length == 0) Config.MessageType = "text";
        if (Config.HeartbeatInterval < 0) Config.HeartbeatInterval = 60;
        _target = new(Config.Target);
        _shared.Init(ruleConfig, Type, Config.Server, ruleConfig.NodeClientInitNow, () => DialAsync().GetAwaiter().GetResult(), c => c.Dispose());
        _shared.BindChain(configuration);
    }

    private async Task<Connection> DialAsync()
    {
        var ws = new ClientWebSocket();
        Configure(ws.Options);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Config.ConnectTimeout > 0 ? Config.ConnectTimeout : 45));
        try { await ws.ConnectAsync(new Uri(Config.Server), cts.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or UriFormatException or ArgumentException or HttpRequestException)
        {
            ws.Dispose();
            throw new RuleGoException($"dial {Config.Server}: {e.Message}", e);
        }
        var c = new Connection(ws);
        if (Config.HeartbeatInterval > 0) _ = WatchAsync(c);
        return c;
    }

    /// <summary>Handshake headers, subprotocol, TLS check and keep-alive from the configuration.</summary>
    private void Configure(ClientWebSocketOptions options)
    {
        foreach (var (k, v) in Config.Headers ?? []) options.SetRequestHeader(k, v);
        if (Config.Subprotocol.Length > 0) options.AddSubProtocol(Config.Subprotocol);
        options.RemoteCertificateValidationCallback = Tls.ServerCertificateCheck(Config.InsecureSkipVerify);
        options.KeepAliveInterval = TimeSpan.FromSeconds(Config.HeartbeatInterval);
    }

    /// <summary>Drains incoming frames so closure is noticed, then reconnects.</summary>
    private async Task WatchAsync(Connection c)
    {
        try { while (await WsReader.ReadAsync(c.Socket, CancellationToken.None).ConfigureAwait(false) is not null) { } }
        catch (Exception e) when (WsReader.IsClosed(e)) { }
        if (_closed || !ReferenceEquals(_shared.Instance, c)) return;
        _shared.SetStatus(NodeStatus.Reconnecting, "connection lost");
        c.Dispose();
        await ReconnectAsync().ConfigureAwait(false);
    }

    /// <summary>Dials every second until it connects or the node is destroyed.</summary>
    private async Task ReconnectAsync()
    {
        while (!_closed)
        {
            try
            {
                var fresh = await DialAsync().ConfigureAwait(false);
                if (_closed) { fresh.Dispose(); return; }
                _shared.Refresh(fresh);
                _rule.Logger?.Info($"ws reconnected to {Config.Server}");
                return;
            }
            catch (RuleGoException) { await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (_shared.IsBorrower && EndpointPush.Try(ctx, msg, _target, _rule.NodePool, _shared.InstanceId, msg.GetBytes(), _rule.Logger)) return;
        if (await TrySendAsync(msg).ConfigureAwait(false) is { } error) await ctx.TellFailure(msg, error);
        else await ctx.TellSuccess(msg);
    }

    private WebSocketMessageType FrameType(RuleMsg msg) =>
        Config.MessageType == "binary" || msg.DataType == DataTypes.Binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text;

    /// <summary>Null on success. Without a heartbeat nothing else notices a dead connection, so a send error drops it.</summary>
    private async Task<RuleGoException?> TrySendAsync(RuleMsg msg)
    {
        try
        {
            await _shared.Get().Sender.SendAsync(msg.GetBytes(), FrameType(msg)).ConfigureAwait(false);
            return null;
        }
        catch (RuleGoException e) { return e; }
        catch (Exception e) when (WsReader.IsClosed(e) || e is InvalidOperationException)
        {
            if (Config.HeartbeatInterval <= 0) _shared.Close();
            return new RuleGoException(e.Message, e);
        }
    }

    public override void Destroy() { _closed = true; _shared.Close(); }
}

public sealed class MqttClientNodeConfiguration
{
    [Field("Server", "MQTT server address, format: tcp://host:port", Required = true, Ref = "primary")] public string Server { get; set; } = "";
    [Field("Username", "MQTT authentication username", Ref = "shared")] public string Username { get; set; } = "";
    [Field("Password", "MQTT authentication password", Ref = "shared")] public string Password { get; set; } = "";
    [Field("Topic", "Publish topic, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Topic { get; set; } = "";
    [Field("Max Reconnect Interval (ms)", "Max reconnection interval in milliseconds", Ref = "shared")] public int MaxReconnectInterval { get; set; }
    [JsonName("qos"), Field("QoS", "Quality of Service level: 0(at most once), 1(at least once), 2(exactly once)")] public byte Qos { get; set; }
    [Field("Clean Session", "Whether to clear previous session state", Ref = "shared")] public bool CleanSession { get; set; }
    [JsonName("clientId"), Field("Client ID", "MQTT client unique identifier", Ref = "shared")] public string ClientId { get; set; } = "";
    [JsonName("caFile"), Field("CA File", "CA certificate file path", Ref = "shared")] public string CaFile { get; set; } = "";
    [Field("Cert File", "TLS client certificate file path", Ref = "shared")] public string CertFile { get; set; } = "";
    [Field("Cert Key File", "TLS client private key file path", Ref = "shared")] public string CertKeyFile { get; set; } = "";
}

public sealed class MqttClientNode : NodeBase, ISharedNode, IDesc, IConnectionStatus, IBorrower
{
    private readonly SharedNode<MqttClientWrapper> _shared = new();
    private Template _topic = null!;
    public MqttClientNodeConfiguration Config { get; } = new() { Topic = "/device/msg", Server = "127.0.0.1:1883", MaxReconnectInterval = 60 };
    public override string Type => "mqttClient";
    public override INode New() => new MqttClientNode();
    public string Desc => "MQTT client for publishing messages to MQTT brokers. Topic supports ${metadata.key} and ${msg.key} substitution. QoS 0/1/2. Auto-reconnection. Routes to Success/Failure";
    public object? GetInstance() => _shared.Get();
    public StatusInfo ConnectionStatus() => _shared.Instance is { } c ? c.IsConnected ? new(NodeStatus.Connected) : new(NodeStatus.Reconnecting, "connection lost") : _shared.ConnectionStatus();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Server;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        MqttConfiguration.NormalizeKeys(configuration);
        Maps.Decode(configuration, Config);
        _topic = Template.Create(Config.Topic);
        _shared.Init(ruleConfig, Type, Config.Server, ruleConfig.NodeClientInitNow, () => MqttClientWrapper.ConnectAsync(new()
        {
            Server = Config.Server, Username = Config.Username, Password = Config.Password, Qos = Config.Qos, CleanSession = Config.CleanSession, ClientId = Config.ClientId,
            CaFile = Config.CaFile, CertFile = Config.CertFile, CertKeyFile = Config.CertKeyFile, MaxReconnectInterval = TimeSpan.FromSeconds(Config.MaxReconnectInterval < 0 ? 60 : Config.MaxReconnectInterval),
        }, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(), c => c.Dispose(), softFail: true);
        _shared.BindChain(configuration);
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        try { await _shared.Get().PublishAsync(_topic.ExecuteAsString(_topic.HasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null), Config.Qos, msg.GetBytes()).ConfigureAwait(false); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, e); return; }
        await ctx.TellSuccess(msg);
    }

    public override void Destroy() => _shared.Close();
}
