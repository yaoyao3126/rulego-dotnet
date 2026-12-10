using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
namespace RuleGo.Endpoints.Net;

public sealed class RouterMatchOptions
{
    public bool MatchRawData { get; set; }
    public string DataTypeFilter { get; set; } = "";
    public int MinDataLength { get; set; }
    public int MaxDataLength { get; set; }
}

internal sealed class NetRequest(byte[] body, string from, string dataType) : MessageBase
{
    private byte[] _body = body;
    public override byte[] Body() => _body;
    public override void SetBody(byte[] body) => _body = body;
    public override string From() => from;
    public override string GetHeader(string key) => key == NetEndpoint.RemoteAddrKey ? from : base.GetHeader(key);
    public override IEnumerable<KeyValuePair<string, string>> Headers() => [KeyValuePair.Create(NetEndpoint.RemoteAddrKey, from)];
    protected override RuleMsg CreateMsg() => RuleMsg.FromBytes(0, from, dataType, new Metadata { [NetEndpoint.RemoteAddrKey] = from }, _body);
}

internal sealed class NetResponse(Action<byte[]> write, string from, RuleMsg? scoped = null) : MessageBase, IScopedOut
{
    private RuleMsg? _msg = scoped;
    public override string From() => from;
    public override string GetHeader(string key) => key == NetEndpoint.RemoteAddrKey ? from : base.GetHeader(key);
    public override RuleMsg? GetMsg() => _msg;
    public override void SetMsg(RuleMsg? m) => _msg = m;
    public IMessage Scope(RuleMsg msg) => new NetResponse(write, from, msg);
    public override void SetBody(byte[] body)
    {
        // JSON replies are line framed so that line-mode peers can split them.
        if (_msg?.DataType == DataTypes.Json && body.Length > 0 && body[^1] != '\n') body = [.. body, (byte)'\n'];
        base.SetBody(body);
        try { write(body); } catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { Error = e; }
    }
}

/// <summary>Regex routing and payload encoding shared by the net server and client.</summary>
public abstract class NetEndpointBase : EndpointBase
{
    private sealed record Entry(Router Router, Regex? Pattern, RouterMatchOptions? Options);
    private readonly ConcurrentDictionary<string, Entry> _routes = new();
    private StatusInfo _status;
    private readonly Lock _statusLock = new();

    protected void SetStatus(NodeStatus s, string message = "") { lock (_statusLock) _status = new(s, message); }
    public StatusInfo ConnectionStatus() { lock (_statusLock) return _status; }

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        var expr = router.FromPath;
        Regex? re = null;
        if (expr is not ("" or "*" or ".*"))
        {
            try { re = new(expr, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException e) { throw new RuleGoException("error parsing regexp: " + e.Message, e); }
        }
        EnsureRouterId(router);
        var options = args.FirstOrDefault() as RouterMatchOptions;
        if (options is null && args.FirstOrDefault() is Dict d) { options = new(); Maps.Decode(d, options); }
        if (!_routes.TryAdd(router.Id, new(router, re, options))) throw new RuleGoException($"duplicate router {expr}");
        RouterStorage[router.Id] = router;
        return router.Id;
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        if (!_routes.TryRemove(routerId, out _)) throw new RuleGoException($"router: {routerId} not found");
        RouterStorage.TryRemove(routerId, out _);
    }

    internal static (byte[] Data, string DataType) Encode(byte[] src, string encode) => encode.ToLowerInvariant() switch
    {
        "hex" => (Encoding.ASCII.GetBytes(Convert.ToHexStringLower(src)), DataTypes.Text),
        "base64" => (Encoding.ASCII.GetBytes(Convert.ToBase64String(src)), DataTypes.Text),
        "text" or "string" => (src, DataTypes.Text),
        "json" => (src, DataTypes.Json),
        _ => (src, DataTypes.Binary),
    };

    internal async Task DispatchAsync(byte[] raw, string encode, string from, Action<byte[]> write, Action<RuleMsg>? inspect = null)
    {
        if (raw.AsSpan().SequenceEqual("ping"u8)) return;
        var (data, type) = Encode(raw, encode);
        var first = new NetRequest(data, from, type);
        inspect?.Invoke(first.GetMsg()!);
        foreach (var e in _routes.Values)
        {
            if (!Matches(e, raw, data, type)) continue;
            // Routes must not see each other's message edits.
            try { await DoProcessAsync(Context.Background, e.Router, new Exchange(new NetRequest(data, from, type), new NetResponse(write, from))).ConfigureAwait(false); }
            catch (Exception ex) { Logger?.Error($"net endpoint handler err :{ex}"); }
        }
    }

    private static bool Matches(Entry e, byte[] raw, byte[] encoded, string type)
    {
        if (e.Options is { } o && !WithinFilters(o, raw.Length, type)) return false;
        return e.Pattern is null || PatternMatches(e.Pattern, e.Options is { MatchRawData: true } ? raw : encoded);
    }

    /// <summary>Length bounds (0 = unbounded) and the data type filter.</summary>
    private static bool WithinFilters(RouterMatchOptions o, int length, string type)
    {
        if (o.MinDataLength > 0 && length < o.MinDataLength) return false;
        if (o.MaxDataLength > 0 && length > o.MaxDataLength) return false;
        return o.DataTypeFilter.Length == 0 || o.DataTypeFilter.Equals(type, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The pattern against the bytes read as Latin-1 or as UTF-8; a match that times out is no match.</summary>
    private static bool PatternMatches(Regex pattern, byte[] data)
    {
        try { return pattern.IsMatch(Encoding.Latin1.GetString(data)) || pattern.IsMatch(Encoding.UTF8.GetString(data)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Server and client alike: TCP, one packet per line, at most 64 KiB, unless configured otherwise.</summary>
    private protected static (string Protocol, string PacketMode, int MaxPacketSize) FramingDefaults(string protocol, string packetMode, int maxPacketSize) =>
        (protocol.Length > 0 ? protocol : "tcp", packetMode.Length > 0 ? packetMode : PacketSplitter.Line, maxPacketSize > 0 ? maxPacketSize : 65536);

    /// <summary>The ways a connection ends: closed, reset, cancelled or disposed.</summary>
    private protected static bool IsDisconnect(Exception e) => e is IOException or OperationCanceledException or ObjectDisposedException or SocketException;

    internal static bool IsUdp(string protocol) => protocol.StartsWith("udp", StringComparison.Ordinal);
    internal static bool IsUnix(string protocol) => protocol.StartsWith("unix", StringComparison.Ordinal);
    internal static bool IsTcp(string protocol) => protocol is "tcp" or "tcp4" or "tcp6";

    internal static EndPoint Resolve(string protocol, string server, bool listen)
    {
        if (IsUnix(protocol)) return new UnixDomainSocketEndPoint(server);
        var i = server.LastIndexOf(':');
        if (i < 0 || !int.TryParse(server.AsSpan(i + 1), out var port)) throw new RuleGoException($"address {server}: missing port in address");
        return new IPEndPoint(Address(protocol, server[..i].Trim('[', ']'), listen), port);
    }

    /// <summary>No host or 0.0.0.0: any address to listen, loopback to dial; else a literal, else DNS preferring the protocol's family.</summary>
    private static IPAddress Address(string protocol, string host, bool listen)
    {
        if (host is "" or "0.0.0.0") return listen ? IPAddress.Any : IPAddress.Loopback;
        if (IPAddress.TryParse(host, out var ip)) return ip;
        var family = protocol.EndsWith('6') ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var all = Dns.GetHostAddresses(host);
        return all.FirstOrDefault(a => a.AddressFamily == family) ?? all[0];
    }

    internal static Socket CreateSocket(string protocol, EndPoint ep) => new(ep.AddressFamily, IsUdp(protocol) ? SocketType.Dgram : SocketType.Stream, IsUdp(protocol) ? ProtocolType.Udp : IsUnix(protocol) ? ProtocolType.Unspecified : ProtocolType.Tcp);

    private protected static ComponentForm NetForm(string desc) => ComponentForm.ForEndpoint(desc,
        "Route Pattern", "Regex applied to incoming data to select a router; empty / * / .* matches all (recommended: single default router)");
}

public sealed class NetConfiguration
{
    [Field("Protocol", "Network protocol: tcp, udp, ip4:1, ip6:ipv6-icmp, ip6:58, unix, unixgram. Default: tcp")] public string Protocol { get; set; } = "";
    [Field("Server Address", "Listen address, format host:port or :port, e.g. 0.0.0.0:6335 or :6335", Required = true)] public string Server { get; set; } = "";
    [Field("Read Timeout", "Read timeout in seconds, 0 for no timeout")] public int ReadTimeout { get; set; }
    [Field("Encode", "hex/base64 encode bytes to string; text/string set dataType=TEXT, json set dataType=JSON (keep bytes, readable).")] public string Encode { get; set; } = "";
    [Field("Packet Mode", "Packet splitting mode: line, fixed, delimiter, length_prefix_le, length_prefix_be, length_prefix_le_inc, length_prefix_be_inc")] public string PacketMode { get; set; } = "";
    [Field("Packet Size", "Packet size configuration (meaning varies by PacketMode)")] public int PacketSize { get; set; }
    [Field("Delimiter", "Custom delimiter byte sequence (supports hex format like 0x0A for \\n)")] public string Delimiter { get; set; } = "";
    [Field("Max Packet Size", "Maximum packet size to prevent malicious packets, default 64KB")] public int MaxPacketSize { get; set; }
    public object? SessionKey { get; set; }
    [JsonName("sessionTTL"), Field("Session TTL", "Session idle timeout in seconds, <=0 uses default 1800 (30min)")] public int SessionTtl { get; set; }
}

public sealed class NetEndpoint : NetEndpointBase, ISharedNode, ITargetSender, IComponentDef, ICategory, IConnectionStatus
{
    public const string TypeName = Keys.EndpointTypePrefix + "net", RemoteAddrKey = "remoteAddr";

    private sealed class SocketSender(Socket socket) : ISender, IDisposable
    {
        private readonly Lock _lock = new();
        public void Send(byte[] data)
        {
            lock (_lock) for (var sent = 0; sent < data.Length;) sent += socket.Send(data.AsSpan(sent));
        }
        /// <summary>Closes politely, so the peer sees end of stream rather than a reset.</summary>
        public void Dispose()
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            socket.Dispose();
        }
    }

    private Socket? _socket;
    private CancellationTokenSource _cts = new();
    private SessionKeyResolver _keys = new(null);
    private readonly ConcurrentDictionary<Socket, byte> _clients = new();

    public NetConfiguration Config { get; } = new()
    {
        Protocol = "tcp", ReadTimeout = 60, Server = ":6335", PacketMode = PacketSplitter.Line, PacketSize = 2, Encode = "none", MaxPacketSize = 65536, SessionTtl = 1800,
    };
    public SessionRegistry Sessions { get; } = new();
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new NetEndpoint();
    public object? GetInstance() => this;
    public string Addr => _socket?.LocalEndPoint?.ToString() ?? "";
    public ComponentForm Def() => NetForm("TCP/UDP network server endpoint for receiving and processing network data");

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        (Config.Protocol, Config.PacketMode, Config.MaxPacketSize) = FramingDefaults(Config.Protocol, Config.PacketMode, Config.MaxPacketSize);
        if (Config.SessionTtl <= 0) Config.SessionTtl = 1800;
        Logger = ruleConfig.Logger;
        _keys = new(Config.SessionKey);
    }

    public override Task StartAsync()
    {
        if (!IsTcp(Config.Protocol) && !IsUdp(Config.Protocol) && !IsUnix(Config.Protocol)) throw new RuleGoException($"unsupported protocol: {Config.Protocol}");
        var s = Listen(Resolve(Config.Protocol, Config.Server, listen: true));
        _cts = new();
        _socket = s;
        _ = IsUdp(Config.Protocol) ? ReceiveUdpAsync(s, _cts.Token) : AcceptAsync(s, _cts.Token);
        SetStatus(NodeStatus.Connected);
        if (!IsUdp(Config.Protocol)) Sessions.StartSweeping(TimeSpan.FromSeconds(Config.SessionTtl), TimeSpan.FromSeconds(Config.SessionTtl / 2.0));
        Logger?.Info($"started {Config.Protocol.ToUpperInvariant()} server on {Config.Server}");
        return Task.CompletedTask;
    }

    /// <summary>A bound socket (listening unless UDP); a stale Unix socket file is removed first.</summary>
    private Socket Listen(EndPoint ep)
    {
        if (ep is UnixDomainSocketEndPoint && File.Exists(Config.Server)) File.Delete(Config.Server);
        var s = CreateSocket(Config.Protocol, ep);
        try
        {
            if (IsTcp(Config.Protocol)) s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, !OperatingSystem.IsWindows());
            s.Bind(ep);
            if (!IsUdp(Config.Protocol)) s.Listen(512);
            return s;
        }
        catch (SocketException e)
        {
            s.Dispose();
            throw new RuleGoException($"listen {Config.Protocol} {Config.Server}: {e.Message}", e);
        }
    }

    private async Task AcceptAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException e) { if (ct.IsCancellationRequested) return; Logger?.Error($"accept: {e.Message}"); await Task.Delay(50, CancellationToken.None).ConfigureAwait(false); continue; }
            _clients[client] = 0;
            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        var from = client.RemoteEndPoint?.ToString() ?? "";
        var sender = new SocketSender(client);
        var session = new Session(from, sender);
        Sessions.Add(session);
        try
        {
            var splitter = PacketSplitter.Create(Config.PacketMode, Config.PacketSize, Config.Delimiter, Config.MaxPacketSize);
            await splitter.ReadAllAsync(client, Config.ReadTimeout, packet =>
            {
                session.Touch();
                return DispatchAsync(packet, Config.Encode, from, sender.Send, msg =>
                {
                    if (!session.IsResolved && _keys.Resolve(msg, packet) is { Length: > 0 } key) Sessions.Rekey(session, key);
                });
            }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsDisconnect(e)) { }
        catch (Exception e) { Logger?.Error($"net endpoint handler err :{e.Message}"); }
        finally
        {
            Sessions.Remove(session.Key);
            _clients.TryRemove(client, out _);
            sender.Dispose();
            Logger?.Info("onDisconnect:" + from);
        }
    }

    private async Task ReceiveUdpAsync(Socket s, CancellationToken ct)
    {
        var buffer = new byte[Math.Max(Config.MaxPacketSize, 65536)];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await s.ReceiveFromAsync(buffer, SocketFlags.None, s.LocalEndPoint!, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (r.ReceivedBytes > Config.MaxPacketSize) { Logger?.Warn($"UDP packet too large: {r.ReceivedBytes} > {Config.MaxPacketSize} from {r.RemoteEndPoint}"); continue; }
            var remote = r.RemoteEndPoint;
            await DispatchAsync(buffer[..r.ReceivedBytes], Config.Encode, remote.ToString() ?? "", b => s.SendTo(b, remote)).ConfigureAwait(false);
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
        SetStatus(NodeStatus.Disconnected);
        _cts.Cancel();
        _socket?.Dispose();
        _socket = null;
        foreach (var c in _clients.Keys) c.Dispose();
        Sessions.Clear();
        base.Destroy();
    }
}

public sealed class NetClientConfiguration
{
    [Field("Protocol", "Network protocol: tcp, tcp4, tcp6, udp, udp4, udp6, unix, unixpacket. Default: tcp")] public string Protocol { get; set; } = "";
    [Field("Server Address", "Remote server address, format: host:port", Required = true)] public string Server { get; set; } = "";
    [Field("Connect Timeout", "Connection timeout in seconds, default 5")] public int ConnectTimeout { get; set; }
    [Field("Read Timeout", "Read timeout in seconds, 0 means no timeout")] public int ReadTimeout { get; set; }
    [Field("Reconnect Interval", "Reconnection interval in seconds, default 5, 0 means no reconnect")] public int ReconnectInterval { get; set; }
    [Field("Encode", "Data encoding: hex (hex string), base64 (base64 string), other (default binary)")] public string Encode { get; set; } = "";
    [Field("Packet Mode", "Packet splitting mode: line, fixed, delimiter, length_prefix_le, length_prefix_be, length_prefix_le_inc, length_prefix_be_inc")] public string PacketMode { get; set; } = "";
    [Field("Packet Size", "Packet size configuration (meaning varies by PacketMode)")] public int PacketSize { get; set; }
    [Field("Delimiter", "Custom delimiter, only effective when PacketMode is delimiter. Supports hex format like 0x0D0A")] public string Delimiter { get; set; } = "";
    [Field("Max Packet Size", "Maximum packet size to prevent malicious packets, default 64KB")] public int MaxPacketSize { get; set; }
    [Field("Heartbeat Interval", "Heartbeat send interval in seconds, 0 means no heartbeat")] public int HeartbeatInterval { get; set; }
    [Field("Heartbeat Data", "Heartbeat packet content. Supports hex format like 0x0D0A. Default: ping\\n")] public string HeartbeatData { get; set; } = "";
}

public sealed class NetClientEndpoint : NetEndpointBase, IComponentDef, ICategory, IConnectionStatus
{
    public const string TypeName = Keys.EndpointTypePrefix + "net_client";
    private CancellationTokenSource _cts = new();
    private Socket? _socket;
    private readonly Lock _writeLock = new();

    public NetClientConfiguration Config { get; } = new() { Protocol = "tcp", ConnectTimeout = 5, ReconnectInterval = 5, PacketMode = PacketSplitter.Line, PacketSize = 2, Encode = "none", MaxPacketSize = 65536 };
    public Action<Socket>? OnHeartbeat { get; set; }
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new NetClientEndpoint();
    public ComponentForm Def() => NetForm("TCP/UDP network client endpoint for connecting to remote servers");

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        (Config.Protocol, Config.PacketMode, Config.MaxPacketSize) = FramingDefaults(Config.Protocol, Config.PacketMode, Config.MaxPacketSize);
        if (Config.ConnectTimeout <= 0) Config.ConnectTimeout = 5;
        Logger = ruleConfig.Logger;
    }

    public override Task StartAsync() => ConnectAsync();

    private async Task ConnectAsync()
    {
        Socket s;
        try
        {
            var ep = Resolve(Config.Protocol, Config.Server, listen: false);
            s = CreateSocket(Config.Protocol, ep);
            using var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            t.CancelAfter(TimeSpan.FromSeconds(Config.ConnectTimeout));
            try { await s.ConnectAsync(ep, t.Token).ConfigureAwait(false); } catch { s.Dispose(); throw; }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or RuleGoException)
        {
            if (Config.ReconnectInterval > 0) SetStatus(NodeStatus.Reconnecting, e.Message);
            throw new RuleGoException($"net client connect to {Config.Server} failed: {e.Message}", e);
        }
        _socket = s;
        SetStatus(NodeStatus.Connected);
        Logger?.Info($"net client connected to {Config.Server}");
        OnEventHandler?.Invoke(EndpointEvents.Connect, s);
        var life = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _ = ReadLoopAsync(s, life);
        if (Config.HeartbeatInterval > 0) _ = HeartbeatAsync(s, life.Token);
    }

    private async Task ReadLoopAsync(Socket s, CancellationTokenSource life)
    {
        var ct = life.Token;
        var from = s.RemoteEndPoint?.ToString() ?? "";
        try
        {
            if (IsUdp(Config.Protocol)) await ReceiveDatagramsAsync(s, from, ct).ConfigureAwait(false);
            else
            {
                var splitter = PacketSplitter.Create(Config.PacketMode, Config.PacketSize, Config.Delimiter, Config.MaxPacketSize);
                await splitter.ReadAllAsync(s, Config.ReadTimeout, packet => DispatchAsync(packet, Config.Encode, from, Send), ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (IsDisconnect(e) || e is RuleGoException) { if (e is RuleGoException) Logger?.Error(e.Message); }
        finally { await life.CancelAsync().ConfigureAwait(false); s.Dispose(); }
        if (!_cts.IsCancellationRequested) await ReconnectAsync().ConfigureAwait(false);
    }

    /// <summary>UDP has no end of stream: read errors are logged and retried after a second until cancelled.</summary>
    private async Task ReceiveDatagramsAsync(Socket s, string from, CancellationToken ct)
    {
        var buffer = new byte[Math.Max(Config.MaxPacketSize, 65536)];
        while (true)
        {
            int n;
            try { n = await s.ReceiveAsync(buffer, ct).ConfigureAwait(false); }
            catch (SocketException e)
            {
                Logger?.Warn($"net client UDP read error: {e.Message}");
                await Task.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }
            await DispatchAsync(buffer[..n], Config.Encode, from, Send).ConfigureAwait(false);
        }
    }

    private async Task ReconnectAsync()
    {
        if (Config.ReconnectInterval <= 0) { SetStatus(NodeStatus.Disconnected); return; }
        SetStatus(NodeStatus.Reconnecting, "connection lost");
        OnEventHandler?.Invoke(EndpointEvents.Disconnect);
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Config.ReconnectInterval), _cts.Token).ConfigureAwait(false); await ConnectAsync().ConfigureAwait(false); return; }
            catch (OperationCanceledException) { return; }
            catch (RuleGoException e) { Logger?.Warn($"net client reconnect failed: {e.Message}"); }
        }
    }

    internal byte[] HeartbeatBytes()
    {
        var d = Config.HeartbeatData;
        if (d.Length == 0) return "ping\n"u8.ToArray();
        if (!d.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Encoding.UTF8.GetBytes(d);
        try { return Convert.FromHexString(d.Length % 2 == 0 ? d[2..] : "0" + d[2..]); } catch (FormatException) { return Encoding.UTF8.GetBytes(d); }
    }

    private async Task HeartbeatAsync(Socket s, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Config.HeartbeatInterval));
        var data = HeartbeatBytes();
        try { while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) { if (OnHeartbeat is { } h) h(s); else Send(data); } }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException or RuleGoException) { if (e is not OperationCanceledException) Logger?.Warn($"net client heartbeat send failed: {e.Message}"); }
    }

    public void Send(byte[] data)
    {
        var s = _socket ?? throw new RuleGoException("not connected");
        lock (_writeLock) for (var sent = 0; sent < data.Length;) sent += s.Send(data.AsSpan(sent));
    }

    public override void Destroy()
    {
        _cts.Cancel();
        SetStatus(NodeStatus.Disconnected);
        _socket?.Dispose();
        _socket = null;
        base.Destroy();
    }
}
