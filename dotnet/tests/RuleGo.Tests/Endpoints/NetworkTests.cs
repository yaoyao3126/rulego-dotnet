using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using MQTTnet.Server;
using RuleGo.Components.Action;
using RuleGo.Components.External;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Mqtt;
using RuleGo.Endpoints.Net;
using RuleGo.Endpoints.WebSocket;
namespace RuleGo.Tests.Endpoints;

internal static class Net
{
    private static int _port = 21000;
    public static int Port() => Interlocked.Increment(ref _port);

    public static Config Cfg(Action<Config>? f = null) => T.Config(c => { c.Logger = null; f?.Invoke(c); });
    public static TEndpoint Ep<TEndpoint>(string type, Configuration c, Config? config = null) where TEndpoint : IEndpoint => (TEndpoint)EndpointRegistry.Default.New(type, config ?? Cfg(), c);

    /// <summary>A route that records messages and optionally replies through the chain "echo".</summary>
    public static Router Record(string from, ConcurrentQueue<RuleMsg> into, string? reply = null) => new Router { Id = T.Id() }.From(from).Transform((_, ex) =>
    {
        into.Enqueue(ex.In.GetMsg()!.Copy());
        if (reply is not null) ex.Out.SetBody(Encoding.UTF8.GetBytes(reply));
        return true;
    }).End();

    public static async Task<Socket> Dial(int port, SocketType type = SocketType.Stream)
    {
        var s = new Socket(AddressFamily.InterNetwork, type, type == SocketType.Stream ? ProtocolType.Tcp : ProtocolType.Udp);
        await s.ConnectAsync(IPAddress.Loopback, port);
        return s;
    }

    public static async Task<string> Read(Socket s, int ms = 3000)
    {
        var b = new byte[65536];
        using var cts = new CancellationTokenSource(ms);
        return Encoding.UTF8.GetString(b, 0, await s.ReceiveAsync(b.AsMemory(), cts.Token));
    }

    public static async Task<T1> Within<T1>(Func<T1?> get, int ms = 5000) where T1 : class
    {
        T1? r = null;
        await T.Until(() => (r = get()) is not null, ms);
        return r!;
    }

    public static Task<(RuleMsg Msg, Exception? Err, string Relation)> RunNode(INode node, Configuration conf, RuleMsg msg, Config? config = null)
    {
        node.Init(config ?? Cfg(), conf);
        return RunNode(node, msg, config);
    }

    public static async Task<(RuleMsg Msg, Exception? Err, string Relation)> RunNode(INode node, RuleMsg msg, Config? config = null)
    {
        var tcs = new TaskCompletionSource<(RuleMsg, Exception?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await node.OnMsgAsync(new Golden.MockRuleContext(config ?? Cfg(), (m, r, e) => tcs.TrySetResult((m, e, r))), msg);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}

public class PacketSplitterTests
{
    private static async Task<List<string>> All(string mode, byte[] data, int size = 2, string delimiter = "", int max = 65536)
    {
        var splitter = PacketSplitter.Create(mode, size, delimiter, max);
        var s = new BufferedStream(new MemoryStream(data));
        var r = new List<string>();
        while (await splitter.ReadPacketAsync(s, CancellationToken.None) is { } p) r.Add(Convert.ToHexString(p));
        return r;
    }

    [Theory]
    [InlineData("line", "610A620D0A63", 2, "", "61,62")]
    [InlineData("fixed", "0102030405", 2, "", "0102,0304")]
    [InlineData("delimiter", "610D0A620D0A63", 2, "0x0D0A", "610D0A,620D0A")]
    [InlineData("delimiter", "61234562", 2, "#E", "612345")]
    [InlineData("delimiter", "AA55FF01AA55FF", 2, "0xFF", "AA55FF,01AA55FF")]
    [InlineData("length_prefix_le", "020061620100", 2, "", "02006162")]
    [InlineData("length_prefix_be", "00026162000163", 2, "", "00026162,000163")]
    [InlineData("length_prefix_le_inc", "040061620300FF", 2, "", "04006162,0300FF")]
    [InlineData("length_prefix_be_inc", "00046162", 2, "", "00046162")]
    [InlineData("length_prefix_be", "00000002616200000000", 4, "", "000000026162,00000000")]
    [InlineData("length_prefix_be", "0000026162", 3, "", "0000026162")]
    [InlineData("length_prefix_le", "026162", 1, "", "026162")]
    [InlineData("", "610A", 2, "", "61")]
    public async Task Splits(string mode, string data, int size, string delimiter, string expected) =>
        Assert.Equal(expected.Split(','), await All(mode, Convert.FromHexString(data), size, delimiter));

    /// <summary>splitter_test.go: overlapping and repeated delimiters; a trailing partial packet is dropped at end of stream.</summary>
    [Theory]
    [InlineData("\r\n", "abc\r\ndef\r\n", "abc\r\n|def\r\n")]
    [InlineData("\r\n", "abc\r\r\ndef\r\n", "abc\r\r\n|def\r\n")]
    [InlineData("ab", "xaabyz", "xaab")]
    [InlineData("aab", "aaabxy", "aaab")]
    [InlineData("abab", "abaabababxyz", "abaabab")]
    [InlineData("aa", "aaa", "aa")]
    [InlineData(";", "a;b;;c", "a;|b;|;")]
    [InlineData("END", "aENbEND", "aENbEND")]
    [InlineData("0x0D0A", "a\r\r\nb\r\n", "a\r\r\n|b\r\n")]
    [InlineData("END", "no delimiter", "")]
    public async Task Delimiter_Overlaps(string delimiter, string input, string expected)
    {
        foreach (var oneByte in (bool[])[false, true])
        {
            var splitter = PacketSplitter.Create("delimiter", 2, delimiter, 65536);
            Stream source = new MemoryStream(Encoding.UTF8.GetBytes(input));
            if (oneByte) source = new OneByteStream(source);
            var s = new BufferedStream(source);
            var got = new List<string>();
            while (await splitter.ReadPacketAsync(s, CancellationToken.None) is { } p) got.Add(Encoding.UTF8.GetString(p));
            Assert.Equal(expected, string.Join('|', got));
        }
    }

    private sealed class OneByteStream(Stream inner) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer[..Math.Min(1, buffer.Length)], ct);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task LengthPrefix_AllSizesAndByteOrders()
    {
        var payload = "ABCDEFGH"u8.ToArray();
        for (var size = 1; size <= 4; size++)
            foreach (var big in (bool[])[false, true])
                foreach (var inc in (bool[])[false, true])
                {
                    var length = (uint)(payload.Length + (inc ? size : 0));
                    var prefix = new byte[size];
                    for (var i = 0; i < size; i++) prefix[big ? size - 1 - i : i] = (byte)(length >> (8 * i));
                    byte[] frame = [.. prefix, .. payload];
                    var mode = $"length_prefix_{(big ? "be" : "le")}{(inc ? "_inc" : "")}";
                    Assert.Equal([Convert.ToHexString(frame)], await All(mode, frame, size, max: 1024));
                }
        Assert.Empty(await All("length_prefix_be", [0, 8], 2)); // truncated payload
        Assert.Empty(await All("fixed", "short"u8.ToArray(), 8));
        Assert.Equal(["64617461"], await All("line", "data\r\n"u8.ToArray()));
        Assert.Empty(await All("line", "partial"u8.ToArray()));
    }

    [Theory]
    [InlineData("fixed", 0, "")]
    [InlineData("delimiter", 2, "")]
    [InlineData("delimiter", 2, "0x")]
    [InlineData("delimiter", 2, "0X")]
    [InlineData("delimiter", 2, "0x0")]
    [InlineData("delimiter", 2, "0xZZ")]
    [InlineData("length_prefix_le", 0, "")]
    [InlineData("length_prefix_le", 5, "")]
    [InlineData("nope", 2, "")]
    public void RejectsBadSettings(string mode, int size, string delimiter) => Assert.ThrowsAny<RuleGoException>(() => PacketSplitter.Create(mode, size, delimiter, 1));

    [Fact]
    public async Task EnforcesMaxSizeAndPrefix()
    {
        Assert.Contains("too large", (await Assert.ThrowsAnyAsync<RuleGoException>(() => All("length_prefix_be", [0xFF, 0xFF, 1], max: 100))).Message);
        Assert.Contains("invalid packet length", (await Assert.ThrowsAnyAsync<RuleGoException>(() => All("length_prefix_be_inc", [0, 1, 1]))).Message);
        Assert.Contains("too large", (await Assert.ThrowsAnyAsync<RuleGoException>(() => All("line", new byte[500], max: 100))).Message);
    }
}

public class NetEndpointTests
{
    private static NetEndpoint Server(int port, params (string, object?)[] conf)
    {
        var c = new Configuration { ["protocol"] = "tcp", ["server"] = $"127.0.0.1:{port}", ["encode"] = "text" };
        foreach (var (k, v) in conf) c[k] = v;
        return Net.Ep<NetEndpoint>("endpoint/net", c);
    }

    [Fact]
    public async Task Tcp_LineMode_RoutesByRegex_IgnoresPing_RepliesAndDestroys()
    {
        var port = Net.Port();
        var ep = Server(port);
        ConcurrentQueue<RuleMsg> json = new(), all = new();
        ep.AddRouter(Net.Record("^\\{.*", json, "got json\n"));
        ep.AddRouter(Net.Record("", all));
        await ep.StartAsync();
        using var c = await Net.Dial(port);
        c.Send("ping\nhello\n{\"a\":1}\n"u8);
        Assert.Equal("got json\n", await Net.Read(c));
        await T.Until(() => all.Count == 2);
        Assert.Equal("""{"a":1}""", json.Single().GetData());
        Assert.Equal(c.LocalEndPoint!.ToString(), json.Single().Metadata.GetValue("remoteAddr"));
        Assert.Equal(DataTypes.Text, json.Single().DataType);
        Assert.Equal(NodeStatus.Connected, ep.ConnectionStatus().Status);
        ep.Destroy();
        Assert.Equal(NodeStatus.Disconnected, ep.ConnectionStatus().Status);
        await Assert.ThrowsAnyAsync<SocketException>(() => Net.Dial(port));
        // The port is free again immediately.
        var again = Server(port);
        await again.StartAsync();
        again.Destroy();
    }

    [Fact]
    public async Task Dispose_StopsListening_AndCanRepeat()
    {
        var port = Net.Port();
        var ep = Server(port);
        using (ep)
        {
            await ep.StartAsync();
            using var c = await Net.Dial(port);
        }
        Assert.Equal(NodeStatus.Disconnected, ep.ConnectionStatus().Status);
        await Assert.ThrowsAnyAsync<SocketException>(() => Net.Dial(port));
        ep.Dispose();
    }

    /// <summary>Go TestRouterId, TestNetEndpointConfig, TestConfigDefaults, TestBoundaryConditions, TestNetMetaMethods, TestNetMessageUnitBranches.</summary>
    [Fact]
    public async Task Config_Defaults_Meta_RouterIds()
    {
        var ep = Net.Ep<NetEndpoint>("endpoint/net", new() { ["server"] = "127.0.0.1:0" });
        Assert.Equal(("tcp", "line", 65536, "127.0.0.1:0"), (ep.Config.Protocol, ep.Config.PacketMode, ep.Config.MaxPacketSize, ep.Id));
        var fixedEp = Net.Ep<NetEndpoint>("endpoint/net", new() { ["server"] = ":0", ["packetMode"] = "fixed", ["packetSize"] = 20 });
        Assert.Equal(("fixed", 20, 65536), (fixedEp.Config.PacketMode, fixedEp.Config.PacketSize, fixedEp.Config.MaxPacketSize));
        Assert.Equal(1024 * 1024, Net.Ep<NetEndpoint>("endpoint/net", new() { ["server"] = ":0", ["maxPacketSize"] = 1024 * 1024 }).Config.MaxPacketSize);

        Assert.Equal("endpoint", ((ICategory)ep).Category);
        Assert.NotEqual("", ep.Def().Desc);
        Assert.NotNull(ep.Def().RouterForm?.From);
        Assert.Same(ep, ep.GetInstance());
        Assert.Equal("", ep.Addr);

        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(null!)).Message);
        Assert.Equal("r1", ep.AddRouter(new Router { Id = "r1" }.From("/device/info").End()));
        Assert.Equal("/device/info", ep.AddRouter(new Router().From("/device/info").End())); // the id defaults to the pattern
        ep.RemoveRouter("/device/info");
        Assert.Equal("router: /device/info not found", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("/device/info")).Message);
        ep.AddRouter(new Router().From("^{.*").End());
        Assert.Equal("duplicate router ^{.*", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router().From("^{.*").End())).Message);
        ep.RemoveRouter("r1");
        ep.RemoveRouter("^{.*");

        // "", "*" and ".*" all match everything.
        ConcurrentQueue<RuleMsg> a = new(), b = new(), c = new();
        ep.AddRouter(Net.Record("", a));
        ep.AddRouter(Net.Record("*", b));
        ep.AddRouter(Net.Record(".*", c));
        await ep.StartAsync();
        try
        {
            Assert.NotEqual("0", ep.Addr.Split(':')[^1]);
            using var s = await Net.Dial(int.Parse(ep.Addr.Split(':')[^1]));
            s.Send("xyz\n"u8);
            await T.Until(() => a.Count == 1 && b.Count == 1 && c.Count == 1);
        }
        finally { ep.Destroy(); }

        var request = new NetRequest([], "", DataTypes.Text);
        Assert.Equal(("", "", ""), (Encoding.UTF8.GetString(request.Body()), request.GetHeader(NetEndpoint.RemoteAddrKey), request.GetParam("any")));
    }

    /// <summary>Go TestDelimiterEndpoint: hex delimiter, several frames in one write, a reply per frame.</summary>
    [Fact]
    public async Task DelimiterMode_FramesAndReplies()
    {
        var port = Net.Port();
        var ep = Server(port, ("packetMode", "delimiter"), ("delimiter", "0x0D0A"));
        ConcurrentQueue<string> got = new();
        ep.AddRouter(new Router().From("").Transform((_, ex) =>
        {
            var cmd = ex.In.GetMsg()!.GetData();
            got.Enqueue(cmd);
            ex.Out.SetBody(Encoding.UTF8.GetBytes(cmd.TrimEnd('\r', '\n') switch { "AT+INFO" => "OK Device: RuleGo-Test\r\n", "TEMP,01" => "ACK,TEMP,01,OK\r\n", _ => "ERROR Unknown command\r\n" }));
            return true;
        }).End());
        await ep.StartAsync();
        try
        {
            using var s = await Net.Dial(port);
            s.Send("AT+INFO\r\nTEMP,01\r\nBOGUS\r\n"u8);
            var replies = "";
            await T.Until(() => { if (s.Available > 0) replies += Net.Read(s).GetAwaiter().GetResult(); return replies.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length == 3; });
            Assert.Equal(["AT+INFO\r\n", "TEMP,01\r\n", "BOGUS\r\n"], got); // as in Go, the packet keeps its delimiter
            Assert.Contains("Device: RuleGo-Test", replies);
            Assert.Contains("ACK,TEMP,01,OK", replies);
            Assert.Contains("Unknown command", replies);
        }
        finally { ep.Destroy(); }
    }

    [Fact]
    public void Routers_InvalidRegex_DuplicateAndMissing()
    {
        var ep = Server(Net.Port());
        Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router().From("(").To("chain:x").End()));
        ep.AddRouter(new Router { Id = "r" }.From(".*").To("chain:x").End());
        Assert.Contains("duplicate", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router { Id = "r" }.From(".*").To("chain:x").End())).Message);
        ep.RemoveRouter("r");
        Assert.Contains("not found", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("r")).Message);
    }

    [Theory]
    [InlineData("none", "BINARY", "AB")]
    [InlineData("hex", "TEXT", "4142")]
    [InlineData("base64", "TEXT", "QUI=")]
    [InlineData("text", "TEXT", "AB")]
    [InlineData("string", "TEXT", "AB")]
    [InlineData("json", "JSON", "AB")]
    public async Task Encodes(string encode, string dataType, string data)
    {
        var port = Net.Port();
        var ep = Server(port, ("encode", encode));
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("*", got));
        await ep.StartAsync();
        using var c = await Net.Dial(port);
        c.Send("AB\n"u8);
        await T.Until(() => !got.IsEmpty);
        Assert.Equal((dataType, data), (got.Single().DataType, got.Single().GetData()));
        ep.Destroy();
    }

    [Fact]
    public async Task RouterMatchOptionsFilter()
    {
        var port = Net.Port();
        var ep = Server(port, ("encode", "hex"));
        ConcurrentQueue<RuleMsg> raw = new(), small = new(), binary = new(), encoded = new();
        ep.AddRouter(Net.Record("^AB", raw), new RouterMatchOptions { MatchRawData = true });
        ep.AddRouter(Net.Record("^4142", encoded));
        ep.AddRouter(Net.Record("", small), new RouterMatchOptions { MinDataLength = 1, MaxDataLength = 2 });
        ep.AddRouter(Net.Record("", binary), new RouterMatchOptions { DataTypeFilter = "BINARY" });
        await ep.StartAsync();
        using var c = await Net.Dial(port);
        c.Send("AB\nABCD\n"u8);
        await T.Until(() => raw.Count == 2 && encoded.Count == 2);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal((1, 0), (small.Count, binary.Count));
        ep.Destroy();
    }

    [Fact]
    public async Task FixedAndLengthPrefix_AcrossSegments()
    {
        var port = Net.Port();
        var ep = Server(port, ("packetMode", "length_prefix_be"), ("encode", "hex"));
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("", got));
        await ep.StartAsync();
        using var c = await Net.Dial(port);
        foreach (var b in (byte[])[0, 3, 1, 2, 3, 0, 1]) { c.Send([b]); await Task.Delay(5, TestContext.Current.CancellationToken); }
        c.Send([9]);
        await T.Until(() => got.Count == 2);
        Assert.Equal(["0003010203", "000109"], got.Select(m => m.GetData()));
        ep.Destroy();
    }

    [Fact]
    public async Task Udp_EchoesAndDropsOversize()
    {
        var port = Net.Port();
        var ep = Server(port, ("protocol", "udp"), ("maxPacketSize", 100));
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("", got, "pong"));
        await ep.StartAsync();
        using var c = await Net.Dial(port, SocketType.Dgram);
        c.Send(new byte[200]);
        c.Send("hi"u8);
        Assert.Equal("pong", await Net.Read(c));
        Assert.Equal("hi", got.Single().GetData());
        ep.Destroy();
        Assert.ThrowsAny<RuleGoException>(() => Server(1, ("server", "noport")).StartAsync().GetAwaiter().GetResult());
        Assert.ThrowsAny<RuleGoException>(() => Server(1, ("protocol", "ip4:1")).StartAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task RuleChainReply_JsonGetsNewline()
    {
        var port = Net.Port();
        T.New("net_echo", T.Chain("net_echo", [T.Js("s", "msg={'echo':msg};return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':'JSON'};")], []), Net.Cfg());
        var ep = Server(port, ("encode", "json"));
        ep.AddRouter(new Router().From("").To("chain:net_echo").Process(Processors.Out.Get("responseToBody")!).End());
        await ep.StartAsync();
        using var c = await Net.Dial(port);
        c.Send("{\"a\":1}\n"u8);
        Assert.Equal("{\"echo\":{\"a\":1}}\n", await Net.Read(c));
        ep.Destroy();
        T.Del("net_echo");
    }

    [Fact]
    public async Task Sessions_ResolveKey_Push_Broadcast_Sweep()
    {
        var port = Net.Port();
        var ep = Server(port, ("encode", "json"), ("sessionKey", "${msg.deviceId}"), ("sessionTTL", 1));
        ep.AddRouter(Net.Record("", new()));
        await ep.StartAsync();
        using var a = await Net.Dial(port);
        using var b = await Net.Dial(port);
        // Without a key the session is addressed by its full remote address only.
        await T.Until(() => ep.Sessions.Lookup(a.LocalEndPoint!.ToString()!).Count == 1);
        Assert.Empty(ep.Sessions.Lookup(((System.Net.IPEndPoint)a.LocalEndPoint!).Address.ToString()));
        a.Send("{\"deviceId\":\"DEV_A\"}\n"u8);
        b.Send("{\"deviceId\":\"DEV_B\"}\n"u8);
        await T.Until(() => ep.Sessions.Lookup("DEV_A").Count == 1 && ep.Sessions.Lookup("DEV_B").Count == 1);
        a.Send("{\"deviceId\":\"OTHER\"}\n"u8); // the first resolved key sticks
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal((1, 0), (ep.Sessions.Lookup("DEV_A").Count, ep.Sessions.Lookup("OTHER").Count));
        Assert.Equal((1, 0), ep.SendToTarget("DEV_A", "x"u8.ToArray()));
        Assert.Equal("x", await Net.Read(a));
        Assert.Equal((2, 0), ep.SendToTarget("*", "y"u8.ToArray()));
        Assert.Equal(("y", "y"), (await Net.Read(a), await Net.Read(b)));
        Assert.ThrowsAny<RuleGoException>(() => ep.SendToTarget("GHOST", []));
        // Idle sessions are closed by the TTL sweep.
        await T.Until(() => ep.Sessions.Count == 0);
        Assert.Equal("", await Net.Read(a));
        ep.Destroy();
    }

    [Fact]
    public async Task ManyClientsConcurrently()
    {
        var port = Net.Port();
        var ep = Server(port);
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("", got));
        await ep.StartAsync();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            using var c = await Net.Dial(port);
            for (var j = 0; j < 50; j++) await c.SendAsync(Encoding.UTF8.GetBytes($"{i}-{j}\n"));
            c.Shutdown(SocketShutdown.Send);
        }));
        await T.Until(() => got.Count == 2000);
        Assert.Equal(2000, got.Select(m => m.GetData()).Distinct().Count());
        await T.Until(() => ep.Sessions.Count == 0);
        ep.Destroy();
    }
}

public class NetClientEndpointTests
{
    private static NetClientEndpoint Client(int port, params (string, object?)[] conf)
    {
        var c = new Configuration { ["server"] = $"127.0.0.1:{port}", ["encode"] = "text", ["reconnectInterval"] = 1 };
        foreach (var (k, v) in conf) c[k] = v;
        return Net.Ep<NetClientEndpoint>("endpoint/net_client", c);
    }

    private static TcpListener Listen(int port) { var l = new TcpListener(IPAddress.Loopback, port); l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); l.Start(); return l; }

    [Fact]
    public async Task Receives_Sends_Heartbeats_Reconnects_Status()
    {
        var port = Net.Port();
        var l = Listen(port);
        var ep = Client(port, ("heartbeatInterval", 1), ("heartbeatData", "0x4842"));
        ConcurrentQueue<RuleMsg> got = new();
        var events = new ConcurrentQueue<string>();
        ep.SetOnEvent((n, _) => events.Enqueue(n));
        ep.AddRouter(Net.Record("", got, "reply"));
        Assert.ThrowsAny<RuleGoException>(() => ep.Send("early"u8.ToArray()));
        await ep.StartAsync();
        Assert.Equal(NodeStatus.Connected, ep.ConnectionStatus().Status);
        var s = await l.AcceptSocketAsync(TestContext.Current.CancellationToken);
        s.Send("hello\n"u8);
        Assert.Equal("reply", await Net.Read(s));
        Assert.Equal("hello", got.Single().GetData());
        ep.Send("out"u8.ToArray());
        Assert.Equal("out", await Net.Read(s));
        Assert.Equal("HB", await Net.Read(s));
        s.Dispose();
        await T.Until(() => ep.ConnectionStatus().Status == NodeStatus.Reconnecting);
        var s2 = await l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await T.Until(() => ep.ConnectionStatus().Status == NodeStatus.Connected);
        s2.Send("again\n"u8);
        await T.Until(() => got.Count == 2);
        Assert.Equal([EndpointEvents.Connect, EndpointEvents.Disconnect, EndpointEvents.Connect], events);
        ep.Destroy();
        Assert.Equal(NodeStatus.Disconnected, ep.ConnectionStatus().Status);
        l.Stop();
    }

    /// <summary>Go TestNetClientType, TestNetClientConfig, TestNetClientRouter, TestNetClientMetaAndHeartbeatData, TestNetClientHeartbeatHexData, TestNetClientEncode.</summary>
    [Fact]
    public void TypeDefaults_Config_Routers_Meta()
    {
        var d = Net.Ep<NetClientEndpoint>("endpoint/net_client", new() { ["server"] = "127.0.0.1:9999" });
        Assert.Equal(("endpoint/net_client", "127.0.0.1:9999"), (d.Type, d.Id));
        Assert.Equal(("tcp", 5, 5, "line"), (d.Config.Protocol, d.Config.ConnectTimeout, d.Config.ReconnectInterval, d.Config.PacketMode));
        var c = Net.Ep<NetClientEndpoint>("endpoint/net_client", new()
        {
            ["server"] = "192.168.1.100:8080", ["protocol"] = "tcp", ["connectTimeout"] = 10, ["readTimeout"] = 30, ["reconnectInterval"] = 3, ["encode"] = "hex",
        });
        Assert.Equal(("192.168.1.100:8080", "tcp", 10, 30, 3, "line", "hex"), (c.Config.Server, c.Config.Protocol, c.Config.ConnectTimeout, c.Config.ReadTimeout, c.Config.ReconnectInterval, c.Config.PacketMode, c.Config.Encode));
        Assert.Equal("endpoint", ((ICategory)d).Category);
        Assert.NotEqual("", d.Def().Desc);

        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => d.AddRouter(null!)).Message);
        Assert.Equal("r1", d.AddRouter(new Router { Id = "r1" }.From("").End()));
        Assert.ThrowsAny<RuleGoException>(() => d.AddRouter(new Router { Id = "r1" }.From("").End()));
        d.RemoveRouter("r1");
        Assert.Equal("router: r1 not found", Assert.ThrowsAny<RuleGoException>(() => d.RemoveRouter("r1")).Message);
        Assert.ThrowsAny<RuleGoException>(() => d.AddRouter(new Router().From("[a-z{1,5}").End()));

        Assert.Equal([0x0D, 0x0A], Client(1, ("heartbeatData", "0x0D0A")).HeartbeatBytes());
        Assert.Equal([0x0A], Client(1, ("heartbeatData", "0x0A")).HeartbeatBytes());
    }

    [Fact]
    public async Task ConnectFailure_Udp_HeartbeatCallbackAndDefaults()
    {
        var ep = Client(Net.Port());
        Assert.Contains("failed", (await Assert.ThrowsAnyAsync<RuleGoException>(ep.StartAsync)).Message);
        Assert.Equal(NodeStatus.Reconnecting, ep.ConnectionStatus().Status);
        ep.Destroy();

        var port = Net.Port();
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        var beats = 0;
        var udp = Client(port, ("protocol", "udp"), ("heartbeatInterval", 1));
        udp.OnHeartbeat = _ => Interlocked.Increment(ref beats);
        ConcurrentQueue<RuleMsg> got = new();
        udp.AddRouter(Net.Record("", got));
        await udp.StartAsync();
        udp.Send("hi"u8.ToArray());
        var r = await server.ReceiveAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("hi", Encoding.UTF8.GetString(r.Buffer));
        await server.SendAsync("yo"u8.ToArray(), r.RemoteEndPoint, TestContext.Current.CancellationToken);
        await T.Until(() => got.SingleOrDefault()?.GetData() == "yo");
        await T.Until(() => beats > 0);
        udp.Destroy();
        Assert.Equal("ping\n", Encoding.UTF8.GetString(Client(1).HeartbeatBytes()));
        Assert.Equal("abc", Encoding.UTF8.GetString(Client(1, ("heartbeatData", "abc")).HeartbeatBytes()));
        Assert.Equal("0xZZ", Encoding.UTF8.GetString(Client(1, ("heartbeatData", "0xZZ")).HeartbeatBytes()));
    }
}

public class WebSocketEndpointTests
{
    private static WebSocketEndpoint Server(int port, params (string, object?)[] conf)
    {
        var c = new Configuration { ["server"] = $"127.0.0.1:{port}" };
        foreach (var (k, v) in conf) c[k] = v;
        return Net.Ep<WebSocketEndpoint>("endpoint/ws", c);
    }

    private static async Task<ClientWebSocket> Dial(int port, string path = "/ws", string? origin = null)
    {
        var ws = new ClientWebSocket();
        if (origin is not null) ws.Options.SetRequestHeader("Origin", origin);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{path}"), new CancellationTokenSource(5000).Token);
        return ws;
    }

    private static Task Send(ClientWebSocket ws, string s, WebSocketMessageType t = WebSocketMessageType.Text) => ws.SendAsync(Encoding.UTF8.GetBytes(s), t, true, default);
    private static async Task<(string Text, WebSocketMessageType Type)> Read(ClientWebSocket ws)
    {
        var b = new byte[65536];
        var r = await ws.ReceiveAsync(b, new CancellationTokenSource(5000).Token);
        return (Encoding.UTF8.GetString(b, 0, r.Count), r.MessageType);
    }

    [Fact]
    public async Task TextBinaryParamsEventsAndChainReply()
    {
        var port = Net.Port();
        T.New("ws_echo", T.Chain("ws_echo", [T.Js("s", "msg={'id':metadata.id,'q':metadata.q,'type':metadata.messageType};return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':'JSON'};")], []), Net.Cfg());
        var ep = Server(port);
        var events = new ConcurrentQueue<string>();
        ep.SetOnEvent((n, _) => events.Enqueue(n));
        ep.AddRouter(new Router().From("/ws/:id").To("chain:ws_echo").Process(Processors.Out.Get("responseToBody")!).End());
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("/rec", got));
        await ep.StartAsync();
        using (var ws = await Dial(port, "/ws/7?q=x"))
        {
            await Send(ws, "{}");
            Assert.Equal(("""{"id":"7","q":"x","type":"1"}""", WebSocketMessageType.Text), await Read(ws));
            await Send(ws, "bin", WebSocketMessageType.Binary);
            Assert.Equal(("""{"id":"7","q":"x","type":"2"}""", WebSocketMessageType.Binary), await Read(ws));
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, TestContext.Current.CancellationToken);
        }
        await T.Until(() => events.Contains(EndpointEvents.Disconnect));
        Assert.Contains(EndpointEvents.Connect, events);
        using (var ws = await Dial(port, "/rec"))
        {
            await Send(ws, new string('x', 100_000));
            await T.Until(() => got.Count == 1);
            Assert.Equal(100_000, got.Single().GetData().Length);
            Assert.Equal(DataTypes.Json, got.Single().DataType);
        }
        using var plain = new HttpClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await plain.GetAsync($"http://127.0.0.1:{port}/rec", TestContext.Current.CancellationToken)).StatusCode);
        await Assert.ThrowsAnyAsync<WebSocketException>(() => Dial(port, "/nope"));
        ep.Destroy();
        T.Del("ws_echo");
    }

    [Theory]
    [InlineData(false, "http://evil.example", false)]
    [InlineData(false, null, true)]
    [InlineData(true, "http://evil.example", true)]
    public async Task ChecksOrigin(bool allowCors, string? origin, bool ok)
    {
        var port = Net.Port();
        var ep = Server(port, ("allowCors", allowCors));
        ep.AddRouter(Net.Record("/ws", new()));
        await ep.StartAsync();
        if (ok) (await Dial(port, origin: origin)).Dispose();
        else await Assert.ThrowsAnyAsync<WebSocketException>(() => Dial(port, origin: origin));
        ep.Destroy();
    }

    /// <summary>Go TestRouterId, TestWsEndpointConfig, TestWsMetaMethods and TestWsRestartKeepsUpgradeHandler.</summary>
    [Fact]
    public async Task RouterIds_Meta_RestartKeepsUpgradeRoutes()
    {
        var port = Net.Port();
        var ep = Server(port);
        Assert.Equal($"127.0.0.1:{port}", ep.Id);
        Assert.Equal(":6334", new WebSocketEndpoint().Id); // Go New(): ":6334", allowCors on
        var custom = new WebSocketEndpoint();
        custom.Config.Rest.Server = ":7777";
        Assert.Equal(":7777", custom.Id);
        Assert.Equal("endpoint", ((ICategory)ep).Category);
        Assert.NotNull(ep.Def().RouterForm?.From);
        Assert.Same(ep, ep.GetInstance());
        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(null!)).Message);
        Assert.Equal("r1", ep.AddRouter(new Router { Id = "r1" }.From("/device/info").End()));
        Assert.Equal("/device/info/v2", ep.AddRouter(new Router().From("/device/info/v2").End()));
        ep.RemoveRouter("/device/info/v2");
        Assert.Equal("router: /device/info/v2 not found", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("/device/info/v2")).Message);

        ep.AddRouter(Net.Record("/ws/restart-check", new()));
        await ep.StartAsync();
        using var http = new HttpClient();
        async Task<HttpStatusCode> Probe(string path) { using var r = await http.GetAsync($"http://127.0.0.1:{port}{path}"); return r.StatusCode; }
        await ep.RestartAsync();
        ep.AddRouter(Net.Record("/ws/restart-second", new(), "second"));
        // A plain GET to an upgrade route is refused with 400: the route is still an upgrade route, not a message route.
        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (await Probe("/ws/restart-check"), await Probe("/ws/restart-second")));
        using var ws = await Dial(port, "/ws/restart-second");
        await Send(ws, "x");
        Assert.Equal("second", (await Read(ws)).Text);
        ep.Destroy();
    }

    [Fact]
    public async Task Sessions_RemoveRouter_Restart()
    {
        var port = Net.Port();
        var ep = Server(port, ("sessionKey", "${msg.id}"));
        ep.AddRouter(Net.Record("/ws", new()));
        await ep.StartAsync();
        using var a = await Dial(port);
        await Send(a, """{"id":"A"}""");
        await T.Until(() => ep.Sessions.Lookup("A").Count == 1);
        Assert.Equal((1, 0), ep.SendToTarget("A", "push"u8.ToArray()));
        Assert.Equal("push", (await Read(a)).Text);
        Assert.ThrowsAny<RuleGoException>(() => ep.SendToTarget("B", []));
        a.Abort();
        await T.Until(() => ep.Sessions.Count == 0);
        var id = ep.AddRouter(Net.Record("/tmp", new()));
        (await Dial(port, "/tmp")).Dispose();
        ep.RemoveRouter(id);
        await Assert.ThrowsAnyAsync<WebSocketException>(() => Dial(port, "/tmp"));
        Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter(id));
        ep.Destroy();
        var ep2 = Server(port);
        ep2.AddRouter(Net.Record("/ws", new(), "ok"));
        await ep2.StartAsync();
        using var b = await Dial(port);
        await Send(b, "x");
        Assert.Equal("ok", (await Read(b)).Text);
        ep2.Destroy();
    }

    /// <summary>Go TestWsClientType, TestWsClientConfig, TestWsClientRouter, TestWsClientMetaMethods, TestWsClientCustomHeaders, TestWsClientReconnectFailUntilClose.</summary>
    [Fact]
    public async Task Client_TypeConfig_Routers_Headers_ReconnectUntilDestroy()
    {
        var d = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = "ws://127.0.0.1:9999/ws" });
        Assert.Equal(("endpoint/ws_client", "ws://127.0.0.1:9999/ws", 5, true, true), (d.Type, d.Id, d.Config.ReconnectInterval, d.Config.AllowText, d.Config.AllowBinary));
        var cfg = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new()
        {
            ["server"] = "ws://example.com/stream", ["reconnectInterval"] = 10, ["heartbeatInterval"] = 30, ["allowText"] = false, ["allowBinary"] = true,
            ["headers"] = new Dict { ["Authorization"] = "Bearer token123" },
        });
        Assert.Equal(("ws://example.com/stream", 10, 30, false, true, "Bearer token123"), (cfg.Config.Server, cfg.Config.ReconnectInterval, cfg.Config.HeartbeatInterval, cfg.Config.AllowText, cfg.Config.AllowBinary, cfg.Config.Headers!["Authorization"]));
        Assert.Equal("endpoint", ((ICategory)d).Category);
        Assert.NotNull(d.Def().RouterForm?.From);
        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => d.AddRouter(null!)).Message);
        Assert.Equal("r1", d.AddRouter(new Router { Id = "r1" }.From("").End()));
        Assert.ThrowsAny<RuleGoException>(() => d.AddRouter(new Router { Id = "r1" }.From("").End()));
        d.RemoveRouter("r1");
        Assert.Equal("router: r1 not found", Assert.ThrowsAny<RuleGoException>(() => d.RemoveRouter("r1")).Message);

        // Configured headers go out with the handshake.
        var port = Net.Port();
        var server = Server(port);
        ConcurrentQueue<string> auth = new();
        server.AddRouter(new Router().From("/ws").Transform((_, ex) => { auth.Enqueue(ex.In.GetHeader("Authorization")); ex.Out.SetBody("auth ok"u8.ToArray()); return true; }).End());
        await server.StartAsync();
        var c = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = $"ws://127.0.0.1:{port}/ws", ["headers"] = new Dict { ["Authorization"] = "Bearer test-token-123" } });
        ConcurrentQueue<RuleMsg> replies = new();
        c.AddRouter(Net.Record("", replies));
        await c.StartAsync();
        c.Send("hi"u8.ToArray());
        await T.Until(() => replies.Count == 1);
        Assert.Equal("Bearer test-token-123", auth.Single());
        Assert.Equal("auth ok", replies.Single().GetData());
        c.Destroy();
        server.Destroy();

        // A failed start leaves the client Reconnecting; Destroy ends the retry loop.
        var down = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = $"ws://127.0.0.1:{Net.Port()}/ws", ["reconnectInterval"] = 1 });
        await Assert.ThrowsAnyAsync<RuleGoException>(down.StartAsync);
        Assert.Equal(NodeStatus.Reconnecting, down.ConnectionStatus().Status);
        down.Destroy();
        Assert.Equal(NodeStatus.Disconnected, down.ConnectionStatus().Status);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.Equal(NodeStatus.Disconnected, down.ConnectionStatus().Status); // no retry revived it
    }

    [Fact]
    public async Task Client_HeartbeatCallback_TextFilter_Defaults()
    {
        var port = Net.Port();
        var server = Server(port);
        ConcurrentQueue<RuleMsg> atServer = new(), atClient = new();
        server.AddRouter(Net.Record("/ws", atServer));
        await server.StartAsync();
        var calls = 0;
        var c = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = $"ws://127.0.0.1:{port}/ws", ["heartbeatInterval"] = 1, ["allowText"] = false });
        Assert.Equal((5, false, true), (c.Config.ReconnectInterval, c.Config.AllowText, c.Config.AllowBinary));
        Assert.Equal($"ws://127.0.0.1:{port}/ws", c.Id);
        c.OnHeartbeat = () => { Interlocked.Increment(ref calls); return ([0xAA, 0xBB, 0xCC], WebSocketMessageType.Binary); };
        c.AddRouter(Net.Record("default", atClient));
        Assert.Equal(NodeStatus.None, c.ConnectionStatus().Status);
        await c.StartAsync();
        await T.Until(() => atServer.Any(m => m.DataType == DataTypes.Binary));
        Assert.Equal([0xAA, 0xBB, 0xCC], atServer.First(m => m.DataType == DataTypes.Binary).GetBytes());
        Assert.True(calls > 0);
        server.SendToTarget("*", "text"u8.ToArray());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Empty(atClient); // text frames are filtered out
        c.Destroy();
        Assert.Equal(NodeStatus.Disconnected, c.ConnectionStatus().Status);
        server.Destroy();
    }

    [Theory]
    [InlineData("", "example.com:8081", false, true)]
    [InlineData("http://example.com:8081", "example.com:8081", false, true)]
    [InlineData("https://example.com:8081", "example.com:8081", false, true)]
    [InlineData("http://evil.com", "example.com:8081", false, false)]
    [InlineData("http://example.com:9999", "example.com:8081", false, false)]
    [InlineData("http://evil.com", "example.com:8081", true, true)]
    public void OriginRule(string origin, string host, bool allowCors, bool ok) => Assert.Equal(ok, WebSocketEndpoint.IsOriginAllowed(origin, host, allowCors));

    [Fact]
    public async Task Client_ReceivesFiltersSendsReconnects()
    {
        var port = Net.Port();
        var server = Server(port);
        ConcurrentQueue<RuleMsg> atServer = new(), atClient = new();
        server.AddRouter(Net.Record("/ws", atServer));
        await server.StartAsync();
        var c = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = $"ws://127.0.0.1:{port}/ws", ["reconnectInterval"] = 1, ["heartbeatInterval"] = 1, ["heartbeatData"] = "HB", ["allowBinary"] = false, ["headers"] = new Dict { ["X-Test"] = "1" } });
        c.AddRouter(Net.Record("default", atClient));
        Assert.Contains("duplicate", Assert.ThrowsAny<RuleGoException>(() => { var r = new Router { Id = "d" }.From("x").To("chain:x").End(); c.AddRouter(r); c.AddRouter(r); }).Message);
        Assert.ThrowsAny<RuleGoException>(() => c.Send([]));
        await c.StartAsync();
        c.Send("text"u8.ToArray());
        c.SendBinary("bin"u8.ToArray());
        await T.Until(() => atServer.Count >= 2);
        Assert.Equal(["1", "2"], atServer.Take(2).Select(m => m.Metadata.GetValue("messageType")));
        await T.Until(() => atServer.Any(m => m.GetData() == "HB"));
        server.SendToTarget("*", "down"u8.ToArray());
        await T.Until(() => atClient.Count == 1);
        Assert.Equal("down", atClient.Single().GetData());
        server.Destroy();
        await T.Until(() => c.ConnectionStatus().Status == NodeStatus.Reconnecting);
        var server2 = Server(port);
        server2.AddRouter(Net.Record("/ws", new()));
        await server2.StartAsync();
        await T.Until(() => c.ConnectionStatus().Status == NodeStatus.Connected);
        c.Destroy();
        server2.Destroy();
        var bad = Net.Ep<WebSocketClientEndpoint>("endpoint/ws_client", new() { ["server"] = "ws://127.0.0.1:1" });
        await Assert.ThrowsAnyAsync<RuleGoException>(bad.StartAsync);
        bad.OnDial = _ => throw new InvalidOperationException("denied");
        Assert.Contains("OnDial", (await Assert.ThrowsAnyAsync<RuleGoException>(bad.StartAsync)).Message);
        bad.Destroy();
    }
}

public class SendNodeTests
{
    /// <summary>Go session_push_integration_test.go: a net endpoint in the node pool, a NetNode borrowing it via ref://,
    /// pushing to one device by its resolved session key and broadcasting to all.</summary>
    [Fact]
    public async Task NetNode_PushesThroughPooledEndpoint_ToDeviceAndBroadcast()
    {
        var port = Net.Port();
        var pool = new NodePool();
        var config = Net.Cfg(c => c.NodePool = pool);
        var ep = Net.Ep<NetEndpoint>("endpoint/net", new() { ["server"] = $"127.0.0.1:{port}", ["sessionKey"] = "${msg.deviceId}", ["encode"] = "json" }, config);
        ep.AddRouter(Net.Record("", new()));
        await ep.StartAsync();
        pool.AddNode(ep);
        var devices = new List<Socket>();
        for (var i = 0; i < 3; i++)
        {
            var d = await Net.Dial(port);
            d.Send(Encoding.UTF8.GetBytes($"{{\"deviceId\":\"DEV_0{i}\"}}\n"));
            devices.Add(d);
        }
        await T.Until(() => Enumerable.Range(0, 3).All(i => ep.Sessions.Lookup($"DEV_0{i}").Count == 1));
        var r = await Net.RunNode(new NetNode(), new() { ["server"] = "ref://" + ep.Id, ["target"] = "DEV_01" }, T.Msg("M", "HELLO", dataType: DataTypes.Text), config);
        Assert.Equal("Success", r.Relation);
        Assert.Equal("HELLO", (await Net.Read(devices[1])).TrimEnd());
        r = await Net.RunNode(new NetNode(), new() { ["server"] = "ref://" + ep.Id, ["target"] = "*" }, T.Msg("M", "BCAST", dataType: DataTypes.Text), config);
        Assert.Equal("Success", r.Relation);
        foreach (var d in devices) Assert.Equal("BCAST", (await Net.Read(d)).TrimEnd());
        foreach (var d in devices) d.Dispose();
        pool.Stop();
    }

    [Fact]
    public async Task NetNode_SendsLines_RecoversAndReportsFailure()
    {
        var port = Net.Port();
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var node = new NetNode();
        var accept = l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        Assert.Equal("Success", (await Net.RunNode(node.New(), new() { ["server"] = $"127.0.0.1:{port}" }, T.Msg("M", "hello"))).Relation);
        using (var s = await accept) Assert.Equal("hello\n", await Net.Read(s));

        var n = (NetNode)node.New();
        n.Init(Net.Cfg(), new() { ["server"] = $"127.0.0.1:{port}", ["heartbeatInterval"] = 1 });
        accept = l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        var bin = T.Msg("M", "", dataType: DataTypes.Binary);
        bin.SetBytes([1, 2, 3]);
        Assert.Equal("Success", (await Net.RunNode(n, bin)).Relation);
        var s1 = await accept;
        var buffer = new byte[16];
        Assert.Equal(3, await s1.ReceiveAsync(buffer.AsMemory(), TestContext.Current.CancellationToken));
        Assert.Equal("ping\n", await Net.Read(s1));
        s1.Dispose();
        accept = l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        using var s2 = await accept.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // heartbeat notices and redials
        n.Destroy();
        l.Stop();
        Assert.Equal("Failure", (await Net.RunNode(node.New(), new() { ["server"] = "127.0.0.1:1", ["connectTimeout"] = 1 }, T.Msg("M", "x"))).Relation);
    }

    [Fact]
    public async Task NetNode_ReconnectsOnceAtOnce_WhenTheServerDroppedTheConnection()
    {
        var port = Net.Port();
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var n = new NetNode();
        n.Init(Net.Cfg(), new() { ["server"] = $"127.0.0.1:{port}", ["heartbeatInterval"] = 0 });
        var accept = l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        Assert.Equal("Success", (await Net.RunNode(n, T.Msg("M", "one"))).Relation);
        using (var s1 = await accept)
        {
            Assert.Equal("one\n", await Net.Read(s1));
            s1.LingerState = new LingerOption(true, 0); // reset, so the node's next write fails
        }
        await Task.Delay(200, TestContext.Current.CancellationToken);
        accept = l.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
        Assert.Equal("Success", (await Net.RunNode(n, T.Msg("M", "two"))).Relation);
        using var s2 = await accept.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("two\n", await Net.Read(s2));
        n.Destroy();
        l.Stop();
    }

    [Theory]
    [InlineData("tcp", ":80", true, "0.0.0.0")]
    [InlineData("tcp", "0.0.0.0:80", false, "127.0.0.1")]
    [InlineData("tcp", "[::1]:80", false, "::1")]
    [InlineData("tcp", "localhost:80", false, "127.0.0.1")]
    public void Resolve_ListenAnyDialLoopbackLiteralOrDns(string protocol, string server, bool listen, string address)
    {
        var ep = Assert.IsType<IPEndPoint>(RuleGo.Endpoints.Net.NetEndpointBase.Resolve(protocol, server, listen));
        Assert.Equal((IPAddress.Parse(address), 80), (ep.Address, ep.Port));
    }

    [Fact]
    public void Resolve_Ipv6Protocol_PrefersAnIpv6Address()
    {
        var ep = (IPEndPoint)RuleGo.Endpoints.Net.NetEndpointBase.Resolve("tcp6", "localhost:80", false);
        Assert.True(IPAddress.IsLoopback(ep.Address));
        Assert.Throws<RuleGoException>(() => RuleGo.Endpoints.Net.NetEndpointBase.Resolve("tcp", "localhost", false));
    }

    [Fact]
    public async Task WsNode_DialSendHeadersSubprotocolReconnect()
    {
        var port = Net.Port();
        var ep = Net.Ep<WebSocketEndpoint>("endpoint/ws", new() { ["server"] = $"127.0.0.1:{port}" });
        ConcurrentQueue<RuleMsg> got = new();
        ConcurrentQueue<string> headers = new();
        ep.AddRouter(new Router().From("/ws").Transform((_, ex) => { got.Enqueue(ex.In.GetMsg()!); headers.Enqueue(ex.In.GetHeader("Authorization")); return true; }).End());
        await ep.StartAsync();
        var n = new WsNode();
        n.Init(Net.Cfg(), new() { ["server"] = $"ws://127.0.0.1:{port}/ws", ["headers"] = new Dict { ["Authorization"] = "Bearer t" }, ["heartbeatInterval"] = 1 });
        Assert.Equal("Success", (await Net.RunNode(n, T.Msg("M", "hi"))).Relation);
        await T.Until(() => got.Count == 1);
        Assert.Equal(("hi", "1", "Bearer t"), (got.Single().GetData(), got.Single().Metadata.GetValue("messageType"), headers.Single()));
        var bin = T.Msg("M", "", dataType: DataTypes.Binary);
        bin.SetBytes([9]);
        await Net.RunNode(n, bin);
        await T.Until(() => got.Count == 2);
        Assert.Equal("2", got.Last().Metadata.GetValue("messageType"));
        ep.Destroy();
        await T.Until(() => n.ConnectionStatus().Status == NodeStatus.Reconnecting);
        Assert.Equal("Failure", (await Net.RunNode(n, T.Msg("M", "x"))).Relation);
        var ep2 = Net.Ep<WebSocketEndpoint>("endpoint/ws", new() { ["server"] = $"127.0.0.1:{port}" });
        ep2.AddRouter(Net.Record("/ws", got));
        await ep2.StartAsync();
        await T.Until(() => n.ConnectionStatus().Status == NodeStatus.Connected, 8000);
        Assert.Equal("Success", (await Net.RunNode(n, T.Msg("M", "back"))).Relation);
        n.Destroy();
        ep2.Destroy();
        Assert.Equal("Failure", (await Net.RunNode(new WsNode(), new() { ["server"] = "ws://127.0.0.1:1" }, T.Msg("M", "x"))).Relation);
    }

    /// <summary>Chain-level addressing: a net/ws node in the same chain pushes to the endpoint's sessions.</summary>
    [Theory]
    [InlineData("net")]
    [InlineData("ws")]
    public async Task RefAddressing_PushBroadcastNoMatch(string type)
    {
        var port = Net.Port();
        var id = T.Id();
        var dsl = $$$"""
            {"ruleChain":{"id":"{{{id}}}","root":true},"metadata":{
              "endpoints":[{"id":"srv","type":"endpoint/{{{type}}}","configuration":{"server":"127.0.0.1:{{{port}}}","encode":"json","sessionKey":"${msg.deviceId}"},
                "routers":[{"id":"r","from":{"path":"{{{(type == "ws" ? "/ws" : "")}}}"},"to":{"path":"{{{id}}}:ok"}}]}],
              "nodes":[{"id":"push","type":"{{{type}}}","configuration":{"server":"ref://srv","target":"${metadata.to}"}},{"id":"ok","type":"functions","configuration":{"functionName":"refOk"}}],"connections":[]}}
            """;
        FunctionsNode.Functions.Register("refOk", (c, m) => { c.TellSuccess(m); });
        var e = T.New(id, dsl, Net.Cfg());
        Func<Task<string>> read;
        if (type == "net")
        {
            var c = await Net.Dial(port);
            c.Send("{\"deviceId\":\"D1\"}\n"u8);
            read = () => Net.Read(c);
        }
        else
        {
            var ws = new ClientWebSocket();
            await ws.ConnectAsync(new($"ws://127.0.0.1:{port}/ws"), TestContext.Current.CancellationToken);
            await ws.SendAsync("""{"deviceId":"D1"}"""u8.ToArray(), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
            read = async () => { var b = new byte[100]; var r = await ws.ReceiveAsync(b, new CancellationTokenSource(3000).Token); return Encoding.UTF8.GetString(b, 0, r.Count); };
        }
        async Task<(RuleMsg Msg, Exception? Err, string Relation)> Push(string to) => await T.Run(e, T.Msg("M", "cmd", T.Md(("to", to)), DataTypes.Text), Options.StartNode("push"));
        var end = Environment.TickCount64 + 5000;
        var first = await Push("D1");
        while (first.Relation != "Success" && Environment.TickCount64 < end) { await Task.Delay(50, TestContext.Current.CancellationToken); first = await Push("D1"); }
        Assert.True(first.Relation == "Success", first.Err?.Message);
        Assert.StartsWith("cmd", await read());
        Assert.Equal("Success", (await Push("*")).Relation);
        Assert.StartsWith("cmd", await read());
        Assert.Equal("Failure", (await Push("GHOST")).Relation);
        // An empty target must not broadcast.
        var empty = await Push("");
        Assert.Equal("Failure", empty.Relation);
        Assert.Contains("resolved to empty", empty.Err!.Message);
        T.Del(id);
    }
}

public sealed class MqttTests : IAsyncLifetime
{
    private MqttServer _broker = null!;
    private int _port;
    private readonly ConcurrentQueue<string> _clients = new();

    private async Task StartBroker()
    {
        _broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(_port).Build());
        _broker.ValidatingConnectionAsync += a => { _clients.Enqueue(a.ClientId); if (a.UserName == "bad") a.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword; return Task.CompletedTask; };
        await _broker.StartAsync();
    }

    public async ValueTask InitializeAsync() { _port = Net.Port(); await StartBroker(); }
    public async ValueTask DisposeAsync() { await _broker.StopAsync(); _broker.Dispose(); }

    private MqttConfiguration Conf() => new() { Server = $"127.0.0.1:{_port}", Qos = 1 };

    [Fact]
    public async Task Client_PubSub_Wildcard_Unsubscribe_Reconnect()
    {
        var c = await MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.True(c.IsConnected);
        ConcurrentQueue<MqttMessage> got = new();
        await c.RegisterHandlerAsync("a/+/b", 1, m => { got.Enqueue(m); return Task.CompletedTask; });
        await c.PublishAsync("a/1/b", 1, "x"u8.ToArray());
        await c.PublishAsync("a/1/c", 1, "y"u8.ToArray());
        await T.Until(() => got.Count == 1);
        Assert.Equal("a/1/b", got.Single().Topic);
        await _broker.StopAsync();
        _broker.Dispose();
        await T.Until(() => !c.IsConnected);
        Assert.Contains("not connected", (await Assert.ThrowsAnyAsync<RuleGoException>(() => c.PublishAsync("a/1/b", 0, []))).Message);
        await StartBroker();
        await T.Until(() => c.IsConnected, 15000);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await c.PublishAsync("a/2/b", 1, "z"u8.ToArray());
        await T.Until(() => got.Count == 2);
        await c.UnregisterHandlerAsync("a/+/b");
        await c.PublishAsync("a/2/b", 1, "z"u8.ToArray());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(2, got.Count);
        c.Dispose();
        Assert.StartsWith("rulego/", _clients.First());
        await Assert.ThrowsAnyAsync<RuleGoException>(() => MqttClientWrapper.ConnectAsync(new() { Server = "127.0.0.1:1" }, TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        Assert.Equal(("h", 8883, true), MqttClientWrapper.ParseServer("ssl://h:8883"));
        Assert.Equal(("h", 1883, false), MqttClientWrapper.ParseServer("tcp://h"));
    }

    [Fact]
    public async Task Endpoint_Subscribes_Responds_And_Detects_Type()
    {
        T.New("mqtt_echo", T.Chain("mqtt_echo", [T.Js("s", "metadata.responseTopic='out/'+metadata.topic;return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType};")], []), Net.Cfg());
        var ep = Net.Ep<MqttEndpoint>("mqtt", new() { ["server"] = $"127.0.0.1:{_port}", ["qOS"] = 1 });
        Assert.Equal(1, ep.Config.Qos);
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("in/#", got));
        ep.AddRouter(new Router().From("echo/+").To("chain:mqtt_echo").Process(Processors.Out.Get("responseToBody")!).End());
        await ep.StartAsync();
        Assert.Equal(NodeStatus.Connected, ep.ConnectionStatus().Status);
        using var c = await MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        ConcurrentQueue<MqttMessage> replies = new();
        await c.RegisterHandlerAsync("out/#", 1, m => { replies.Enqueue(m); return Task.CompletedTask; });
        await c.PublishAsync("in/a", 1, """{"a":1}"""u8.ToArray());
        await c.PublishAsync("in/b", 1, "not json"u8.ToArray());
        await T.Until(() => got.Count == 2);
        Assert.Equal([("JSON", "in/a"), ("TEXT", "in/b")], got.Select(m => (m.DataType, m.Metadata.GetValue("topic"))).Order());
        await c.PublishAsync("echo/1", 1, """{"e":1}"""u8.ToArray());
        await T.Until(() => replies.Count == 1);
        Assert.Equal(("out/echo/1", """{"e":1}"""), (replies.Single().Topic, Encoding.UTF8.GetString(replies.Single().Payload)));
        // Routes added while running subscribe immediately, and can be removed.
        var id = ep.AddRouter(Net.Record("late/x", got));
        await c.PublishAsync("late/x", 1, "1"u8.ToArray());
        await T.Until(() => got.Count == 3);
        ep.RemoveRouter(id);
        await c.PublishAsync("late/x", 1, "2"u8.ToArray());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(3, got.Count);
        ep.Destroy();
        T.Del("mqtt_echo");
    }

    /// <summary>Go TestNewClient, TestClientPublishSubscribe, TestClient_ConcurrentAccess and TestClient_RegisterHandlerNoLockStarvation.</summary>
    [Fact]
    public async Task Client_ExplicitId_QosLevels_LargePayload_Concurrency()
    {
        var conf = Conf();
        conf.ClientId = "test-publisher";
        using var pub = await MqttClientWrapper.ConnectAsync(conf, TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.Contains("test-publisher", _clients);
        using var sub = await MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        ConcurrentQueue<MqttMessage> got = new();
        await sub.RegisterHandlerAsync("test/topic", 2, m => { got.Enqueue(m); return Task.CompletedTask; });
        foreach (byte qos in (byte[])[0, 1, 2]) await pub.PublishAsync("test/topic", qos, Encoding.UTF8.GetBytes($"qos-{qos}"));
        await T.Until(() => got.Count == 3);
        Assert.All(got, m => Assert.StartsWith("qos-", Encoding.UTF8.GetString(m.Payload)));
        var large = new byte[256 * 1024];
        Random.Shared.NextBytes(large);
        await pub.PublishAsync("test/topic", 1, large);
        await T.Until(() => got.Count == 4);
        Assert.Equal(large, got.Last().Payload);

        // Concurrent clients publishing, and handler (un)registration racing with deliveries.
        var clients = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken)));
        await Task.WhenAll(clients.Select((c, i) => c.PublishAsync("test/topic", 1, Encoding.UTF8.GetBytes($"qos-c{i}"))).Concat(
            Enumerable.Range(0, 20).Select(i => sub.RegisterHandlerAsync($"other/{i}", 0, _ => Task.CompletedTask))));
        await T.Until(() => got.Count == 12);
        foreach (var c in clients) c.Dispose();
        await sub.UnregisterHandlerAsync("test/topic");
        await sub.UnregisterHandlerAsync("never/registered");

        // A broker that never answers fails within the timeout instead of hanging.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<RuleGoException>(() => MqttClientWrapper.ConnectAsync(new() { Server = "127.0.0.1:1", ClientId = "test-ctx-abort" }, TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    /// <summary>Go TestRouterId, TestMqttEndpointStatusLifecycle and TestMqttEndpointGracefulShutdown.</summary>
    [Fact]
    public async Task Endpoint_RouterIds_StatusLifecycle_DestroyUnderLoad()
    {
        var ep = Net.Ep<MqttEndpoint>("mqtt", new() { ["server"] = $"127.0.0.1:{_port}", ["qos"] = 1, ["maxReconnectInterval"] = "1s" });
        Assert.Equal($"127.0.0.1:{_port}", ep.Id);
        Assert.Equal("r1", ep.AddRouter(new Router { Id = "r1" }.From("/device/info").End()));
        Assert.Equal("/device/info/2", ep.AddRouter(new Router().From("/device/info/2").End()));
        ep.RemoveRouter("r1");
        ep.RemoveRouter("/device/info/2");
        Assert.Equal("router: /device/info/2 not found", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("/device/info/2")).Message);

        long processed = 0;
        ep.AddRouter(new Router().From("device/+").Transform((_, _) => { Interlocked.Increment(ref processed); return true; }).End());
        await ep.StartAsync();
        Assert.Equal(NodeStatus.Connected, ep.ConnectionStatus().Status);
        await _broker.StopAsync();
        _broker.Dispose();
        await T.Until(() => ep.ConnectionStatus().Status == NodeStatus.Reconnecting);
        await StartBroker();
        await T.Until(() => ep.ConnectionStatus().Status == NodeStatus.Connected, 15000);

        using var c = await MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        for (var i = 0; i < 50 && Interlocked.Read(ref processed) == 0; i++) { await c.PublishAsync("device/1", 1, "x"u8.ToArray()); await Task.Delay(100, TestContext.Current.CancellationToken); }
        Assert.True(Interlocked.Read(ref processed) > 0); // resubscribed after the reconnect
        var flood = Task.Run(async () => { for (var i = 0; i < 200; i++) await c.PublishAsync("device/2", 0, "y"u8.ToArray()); }, TestContext.Current.CancellationToken);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ep.Destroy();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        await flood;
        Assert.True(processed > 0);
        Assert.NotEqual(NodeStatus.Connected, ep.ConnectionStatus().Status);
    }

    /// <summary>Go chain_status_aggregation_test.go: a chain's mqtt endpoint shows up in the chain statuses as
    /// connected, reconnecting during a broker outage, and connected again afterwards.</summary>
    [Fact]
    public async Task ChainStatuses_AggregateMqttEndpoint_AcrossOutage()
    {
        var id = "chain_status_agg_" + _port;
        var e = T.New(id, $$$"""
            {"ruleChain":{"id":"{{{id}}}","root":true},"metadata":{
              "endpoints":[{"id":"ep1","type":"endpoint/mqtt","configuration":{"server":"127.0.0.1:{{{_port}}}","qos":0,"maxReconnectInterval":"1s"},
                "routers":[{"from":{"path":"#"},"to":{"path":"{{{id}}}"}}]}],
              "nodes":[{"id":"n1","type":"comment"}]}}
            """, Net.Cfg());
        StatusInfo Ep1() => ((IChainStatuses)e.RootRuleChainCtx!).Statuses().GetValueOrDefault("ep1");
        await T.Until(() => Ep1().Status == NodeStatus.Connected, 6000);
        await _broker.StopAsync();
        _broker.Dispose();
        await T.Until(() => Ep1().Status == NodeStatus.Reconnecting, 6000);
        await StartBroker();
        await T.Until(() => Ep1().Status == NodeStatus.Connected, 15000);
        T.Del(id);
    }

    [Theory]
    [InlineData("", "{}", "JSON")]
    [InlineData("", "plain", "TEXT")]
    [InlineData("text", "{}", "TEXT")]
    [InlineData("BINARY", "{}", "BINARY")]
    [InlineData("json", "x", "JSON")]
    public void ResolvesDataType(string configured, string body, string expected) => Assert.Equal(expected, MqttEndpoint.ResolveDataType(configured, Encoding.UTF8.GetBytes(body)));

    [Fact]
    public async Task Node_PublishesTemplatedTopic_And_FailsWhenUnreachable()
    {
        using var c = await MqttClientWrapper.ConnectAsync(Conf(), TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        ConcurrentQueue<MqttMessage> got = new();
        await c.RegisterHandlerAsync("dev/#", 1, m => { got.Enqueue(m); return Task.CompletedTask; });
        var n = new MqttClientNode();
        var r = await Net.RunNode(n, new() { ["server"] = $"tcp://127.0.0.1:{_port}", ["topic"] = "dev/${metadata.id}", ["qos"] = 1 }, T.Msg("M", "payload", T.Md(("id", "7"))));
        Assert.Equal("Success", r.Relation);
        await T.Until(() => got.Count == 1);
        Assert.Equal(("dev/7", "payload"), (got.Single().Topic, Encoding.UTF8.GetString(got.Single().Payload)));
        Assert.Equal(NodeStatus.Connected, n.ConnectionStatus().Status);
        n.Destroy();
        var bad = new MqttClientNode();
        bad.Init(Net.Cfg(), new() { ["server"] = "127.0.0.1:1", ["topic"] = "x" }); // soft: init does not fail
        Assert.NotEqual(NodeStatus.Connected, bad.ConnectionStatus().Status);
        bad.Destroy();
    }
}

public class DbClientTests
{
    private static Task<(RuleMsg Msg, Exception? Err, string Relation)> Run(string sql, Metadata? md = null, string data = "{}", params (string, object?)[] conf)
    {
        var c = new Configuration { ["driverName"] = "sqlite3", ["dsn"] = Dsn, ["sql"] = sql };
        foreach (var (k, v) in conf) c[k] = v;
        return Net.RunNode(new DbClientNode(), c, T.Msg("M", data, md));
    }

    private static readonly string Dsn = Path.Combine(Directory.CreateTempSubdirectory("rulego-db").FullName, "t.db");

    [Fact]
    public async Task CrudAgainstSqlite()
    {
        Assert.Equal("Success", (await Run("create table users (id integer primary key, name text, age integer)")).Relation);
        var ins = await Run("insert into users (id,name,age) values (?,?,?)", T.Md(("id", "1"), ("name", "test01")), conf: ("params", new List<object?> { "${metadata.id}", "${metadata.name}", 18 }));
        Assert.Equal(("Success", "1", "1"), (ins.Relation, ins.Msg.Metadata.GetValue("rowsAffected"), ins.Msg.Metadata.GetValue("lastInsertId")));
        await Run("insert into users (id,name,age) values (2,'what?',${msg.age})", data: """{"age":20}""");
        var one = await Run("select * from users where id = ?", T.Md(("id", "1")), conf: [("params", new List<object?> { "${metadata.id}" }), ("getOne", true)]);
        Assert.Equal("""{"age":18,"id":1,"name":"test01"}""", GoJson.Serialize(new Dict(((Dict)GoJson.Parse(one.Msg.GetData())!).OrderBy(p => p.Key))));
        var all = (List<object?>)GoJson.Parse((await Run("select * from users where age>=? and name <> 'x?' order by id", conf: ("params", new List<object?> { 18 }))).Msg.GetData())!;
        Assert.Equal(2, all.Count);
        // IN expansion, including the empty list.
        all = (List<object?>)GoJson.Parse((await Run("select id from users where id in (?) and age > ?", data: """{"ids":[1,2,3]}""", conf: ("params", new List<object?> { "${msg.ids}", 18 }))).Msg.GetData())!;
        Assert.Single(all);
        Assert.Equal("[]", (await Run("select id from users where id in (?)", data: """{"ids":[]}""", conf: ("params", new List<object?> { "${msg.ids}" }))).Msg.GetData());
        var upd = await Run("update users set age = ? where id = ?", conf: ("params", new List<object?> { 21, 1 }));
        Assert.Equal("1", upd.Msg.Metadata.GetValue("rowsAffected"));
        Assert.Equal("2", (await Run("delete from users")).Msg.Metadata.GetValue("rowsAffected"));
        Assert.Equal("Failure", (await Run("select * from nope")).Relation);
        Assert.Equal("Failure", (await Run("${metadata.sql}", T.Md(("sql", "bogus statement")))).Relation);
        Assert.Equal("Success", (await Run("${metadata.sql}", T.Md(("sql", "select 1")))).Relation);
        // Parameters are bound, never spliced.
        Assert.Equal("Success", (await Run("select * from users where name = ?", T.Md(("n", "'; drop table users; --")), conf: ("params", new List<object?> { "${metadata.n}" }))).Relation);
        Assert.Equal("Success", (await Run("select * from users")).Relation);
    }

    /// <summary>Set RULEGO_TEST_PG to a DSN to run against a live PostgreSQL server.</summary>
    [Fact]
    public async Task CrudAgainstPostgres()
    {
        var dsn = Environment.GetEnvironmentVariable("RULEGO_TEST_PG") ?? "";
        Assert.SkipWhen(dsn.Length == 0, "RULEGO_TEST_PG not set");
        (string, object?)[] pg = [("driverName", "postgres"), ("dsn", dsn)];
        async Task<RuleMsg> Ok(string sql, Metadata? md = null, string data = "{}", params (string, object?)[] conf)
        {
            var r = await Run(sql, md, data, [.. pg, .. conf]);
            Assert.True(r.Relation == "Success", $"{sql}: {r.Err}");
            return r.Msg;
        }
        await Ok("drop table if exists users");
        await Ok("create table users (id integer primary key, name varchar(50), age integer)");
        var ins = await Ok("insert into users (id,name,age) values (?,?,?)", T.Md(("id", "1"), ("name", "test01")), conf: ("params", new List<object?> { 1, "${metadata.name}", 18 }));
        Assert.Equal("1", ins.Metadata.GetValue("rowsAffected"));
        await Ok("insert into users (id,name,age) values ($1,$2,$3)", conf: ("params", new List<object?> { 2, "b", 20 }));
        var one = await Ok("select * from users where id = ?", conf: [("params", new List<object?> { 1 }), ("getOne", true)]);
        Assert.Equal("""{"age":18,"id":1,"name":"test01"}""", GoJson.Serialize(new Dict(((Dict)GoJson.Parse(one.GetData())!).OrderBy(x => x.Key))));
        // JSON numbers arrive as doubles and metadata as text; Go's driver accepts both for integer columns.
        var list = await Ok("select id from users where id in (?) order by id", data: """{"ids":[1,2,3]}""", conf: ("params", new List<object?> { "${msg.ids}" }));
        Assert.Equal("""[{"id":1},{"id":2}]""", list.GetData());
        Assert.Equal("1", (await Ok("update users set age = ? where id = ?", T.Md(("age", "21"), ("id", "1")), conf: ("params", new List<object?> { "${metadata.age}", "${metadata.id}" }))).Metadata.GetValue("rowsAffected"));
        Assert.Equal("2", (await Ok("delete from users")).Metadata.GetValue("rowsAffected"));
        Assert.Equal("Failure", (await Run("select * from nope", conf: pg)).Relation);
    }

    /// <summary>Set RULEGO_TEST_MYSQL to a Go-style DSN (user:pass@tcp(host:port)/db) to run against a live MySQL server.</summary>
    [Fact]
    public async Task CrudAgainstMySql()
    {
        var dsn = Environment.GetEnvironmentVariable("RULEGO_TEST_MYSQL") ?? "";
        Assert.SkipWhen(dsn.Length == 0, "RULEGO_TEST_MYSQL not set");
        (string, object?)[] my = [("driverName", "mysql"), ("dsn", dsn)];
        async Task<RuleMsg> Ok(string sql, Metadata? md = null, string data = "{}", params (string, object?)[] conf)
        {
            var r = await Run(sql, md, data, [.. my, .. conf]);
            Assert.True(r.Relation == "Success", $"{sql}: {r.Err}");
            return r.Msg;
        }
        await Ok("drop table if exists users");
        await Ok("create table users (id int auto_increment primary key, name varchar(50), age int, note varchar(20))");
        var ins = await Ok("insert into users (name,age) values (?,?)", T.Md(("name", "test01")), conf: ("params", new List<object?> { "${metadata.name}", 18 }));
        Assert.Equal(("1", "1"), (ins.Metadata.GetValue("rowsAffected"), ins.Metadata.GetValue("lastInsertId")));
        ins = await Ok("insert into users (name,age,note) values ('b',${msg.age},'x?')", data: """{"age":20}""");
        Assert.Equal("2", ins.Metadata.GetValue("lastInsertId"));
        var one = await Ok("select id,name,age from users where id = ?", conf: [("params", new List<object?> { 1 }), ("getOne", true)]);
        Assert.Equal("""{"age":18,"id":1,"name":"test01"}""", GoJson.Serialize(new Dict(((Dict)GoJson.Parse(one.GetData())!).OrderBy(x => x.Key))));
        var list = await Ok("select id from users where id in (?) and note is null order by id", data: """{"ids":[1,2,3]}""", conf: ("params", new List<object?> { "${msg.ids}" }));
        Assert.Equal("""[{"id":1}]""", list.GetData());
        Assert.Equal("[]", (await Ok("select id from users where id in (?)", data: """{"ids":[]}""", conf: ("params", new List<object?> { "${msg.ids}" }))).GetData());
        Assert.Equal("1", (await Ok("update users set age = ? where id = ?", T.Md(("age", "21"), ("id", "1")), conf: ("params", new List<object?> { "${metadata.age}", "${metadata.id}" }))).Metadata.GetValue("rowsAffected"));
        Assert.Equal("Success", (await Run("select * from users where name = ?", T.Md(("n", "'; drop table users; --")), conf: [.. my, ("params", new List<object?> { "${metadata.n}" })])).Relation);
        Assert.Equal("2", (await Ok("delete from users")).Metadata.GetValue("rowsAffected"));
        Assert.Equal("Failure", (await Run("select * from nope", conf: my)).Relation);
        Assert.Equal("Failure", (await Run("select 1", conf: [("driverName", "mysql"), ("dsn", "root:x@tcp(127.0.0.1:1)/test")])).Relation);
    }

    /// <summary>The statements of Go's TestDbClientNode MySQL subtests (DDL, WITH, opType, TRUNCATE/EXPLAIN/DESCRIBE/SHOW, concurrency), with stricter assertions.</summary>
    [Fact]
    public async Task MySql_GoSubtestStatements()
    {
        var dsn = Environment.GetEnvironmentVariable("RULEGO_TEST_MYSQL") ?? "";
        Assert.SkipWhen(dsn.Length == 0, "RULEGO_TEST_MYSQL not set");
        (string, object?)[] my = [("driverName", "mysql"), ("dsn", dsn)];
        async Task<RuleMsg> Ok(string sql, Metadata? md = null, params (string, object?)[] conf)
        {
            var r = await Run(sql, md, "{}", [.. my, .. conf]);
            Assert.True(r.Relation == "Success", $"{sql}: {r.Err}");
            return r.Msg;
        }
        // testExecTypeDDL
        await Ok("DROP TABLE IF EXISTS test_exec");
        Assert.Equal("0", (await Ok("CREATE TABLE IF NOT EXISTS test_exec (id INT PRIMARY KEY, name VARCHAR(50))")).Metadata.GetValue("rowsAffected"));
        Assert.Equal("0", (await Ok("ALTER TABLE test_exec ADD COLUMN age INT DEFAULT 0")).Metadata.GetValue("rowsAffected"));
        Assert.Equal("0", (await Ok("DROP TABLE IF EXISTS test_exec")).Metadata.GetValue("rowsAffected"));

        await Ok("drop table if exists users");
        await Ok("drop table if exists user_backup");
        await Ok("create table users (id int primary key, name varchar(50), age int)");
        await Ok("create table user_backup (id int primary key, name varchar(50))");
        // testExecTypeConfigurable
        await Ok("delete from users ", conf: ("opType", "EXEC"));
        var md = T.Md(("id", "2"), ("name", "test_config"), ("age", "25"));
        Assert.Equal("1", (await Ok("INSERT INTO users (id, name, age) VALUES (?, ?, ?)", md, ("params", new List<object?> { "${metadata.id}", "${metadata.name}", "${metadata.age}" }), ("opType", "EXEC"))).Metadata.GetValue("rowsAffected"));
        Assert.Equal("""[{"age":25,"id":2,"name":"test_config"}]""", (await Ok("SELECT id,name,age FROM users WHERE id = ?", md, ("params", new List<object?> { "${metadata.id}" }), ("opType", "SELECT"))).GetData());
        Assert.ThrowsAny<RuleGoException>(() => new DbClientNode().Init(Net.Cfg(), new() { ["sql"] = "SELECT * FROM users", ["opType"] = "INVALID_TYPE", ["driverName"] = "mysql", ["dsn"] = dsn }));
        // testExecTypeWithStatement
        Assert.Equal("""[{"user_count":1}]""", (await Ok("WITH user_stats AS (\n SELECT COUNT(*) as user_count FROM users\n) SELECT user_count FROM user_stats", conf: ("opType", "select"))).GetData());
        // Go's statement is not valid MySQL (WITH must follow INSERT); Go fails it too, its assertion only checks GetValue is non-nil.
        Assert.Equal("Failure", (await Run("WITH temp_data AS (\n SELECT id, name FROM users WHERE id = ?\n) INSERT INTO user_backup SELECT * FROM temp_data", md, "{}", [.. my, ("params", new List<object?> { "${metadata.id}" }), ("opType", "EXEC")])).Relation);
        Assert.Equal("1", (await Ok("INSERT INTO user_backup WITH temp_data AS (\n SELECT id, name FROM users WHERE id = ?\n) SELECT * FROM temp_data", md, ("params", new List<object?> { "${metadata.id}" }), ("opType", "EXEC"))).Metadata.GetValue("rowsAffected"));
        // testExecTypeOtherStatements: as in Go, only SELECT returns rows; TRUNCATE/EXPLAIN/DESCRIBE/SHOW go through exec,
        // keep the message body and set rowsAffected.
        await Ok("TRUNCATE TABLE users");
        Assert.Equal("[]", (await Ok("SELECT * FROM users")).GetData());
        foreach (var sql in (string[])["EXPLAIN SELECT * FROM users WHERE id = 1", "DESCRIBE users", "SHOW TABLES"])
        {
            var m = await Ok(sql);
            Assert.Equal(("{}", "0"), (m.GetData(), m.Metadata.GetValue("rowsAffected")));
        }
        Assert.Contains("user_backup", (await Ok("SHOW TABLES", conf: ("opType", "SELECT"))).GetData());

        // testConcurrency: one shared node, 1000 concurrent upserts through its pool.
        await Ok("drop table if exists cn_pcs_real");
        await Ok("create table cn_pcs_real (customer_id int, station_id int, pcs_code varchar(20), direct_vol double, n int default 0, primary key (customer_id, station_id, pcs_code))");
        var node = new DbClientNode();
        node.Init(Net.Cfg(), new()
        {
            ["driverName"] = "mysql", ["dsn"] = dsn, ["poolSize"] = 30,
            ["sql"] = "INSERT INTO cn_pcs_real (customer_id, station_id, pcs_code, direct_vol) VALUES (?, ?, ?, ?) ON DUPLICATE KEY UPDATE direct_vol = CASE WHEN VALUES(direct_vol) IS NOT NULL THEN VALUES(direct_vol) ELSE direct_vol END, n = n + 1",
            ["params"] = new List<object?> { "${msg.customer_id}", "${msg.station_id}", "${msg.PcsCode}", "${msg.DirectVol}" },
        });
        var results = await Task.WhenAll(Enumerable.Range(0, 1000).Select(i => Task.Run(() => Net.RunNode(node, T.Msg("M", $$"""{"customer_id":66,"station_id":{{i % 10}},"PcsCode":"Pcs1","DirectVol":848.1}""", dataType: DataTypes.Json)))));
        node.Destroy();
        Assert.All(results, r => Assert.True(r.Relation == "Success", r.Err?.ToString()));
        Assert.Equal("""[{"c":10,"n":990}]""", (await Ok("select count(*) as c, cast(sum(n) as signed) as n from cn_pcs_real")).GetData());
        // Go's version points at a missing shared client; that fails rather than hangs.
        Assert.Equal("Failure", (await Run("select 1", conf: [("driverName", "mysql"), ("dsn", "ref://local_mysql_client_1")])).Relation);
    }

    [Fact]
    public void Expand()
    {
        (string, int) E(string sql, params object?[] v) { var (s, p) = DbClientNode.Expand(sql, [.. v]); return (s, p.Count); }
        Assert.Equal(("a=@p1 and b in (@p2, @p3)", 3), E("a=? and b in (?)", 1, new List<object?> { 1, 2 }));
        Assert.Equal(("a=@p1 and b in (@p2, @p3)", 3), E("a=$1 and b in ($2)", 1, new List<object?> { 1, 2 }));
        Assert.Equal(("b in (NULL)", 0), E("b in (?)", new List<object?>()));
        Assert.Equal(("a='?' and b=@p1", 1), E("a='?' and b=?", 1));
        Assert.Equal(("a=@p1 and b=?", 1), E("a=? and b=?", 1));
        Assert.Equal(("a=@p1", 1), E("a=?", [new byte[] { 1 }]));
    }

    private sealed class NoDelete : ISqlValidator { public void Validate(Config c, string op, string sql) { if (op == "DELETE") throw new RuleGoException("denied"); } }

    [Fact]
    public async Task ValidatorOpTypesAndDsn()
    {
        DbClientNode.GlobalValidator = new NoDelete();
        try
        {
            Assert.Equal("denied", Assert.ThrowsAny<RuleGoException>(() => new DbClientNode().Init(Net.Cfg(), new() { ["driverName"] = "sqlite3", ["dsn"] = Dsn, ["sql"] = "delete from x" })).Message);
            Assert.Equal("denied", (await Run("${metadata.s}", T.Md(("s", "delete from x")))).Err!.Message);
        }
        finally { DbClientNode.GlobalValidator = null; }
        Assert.Equal("unsupported opTypet: FOO", Assert.ThrowsAny<RuleGoException>(() => new DbClientNode().Init(Net.Cfg(), new() { ["opType"] = "foo" })).Message);
        Assert.Equal("sql can not empty", Assert.ThrowsAny<RuleGoException>(() => new DbClientNode().Init(Net.Cfg(), new() { ["sql"] = "" })).Message);
        Assert.Equal("[{\"1\":1}]", (await Run("select 1 as \"1\"", conf: ("opType", "select"))).Msg.GetData());
        var my = new MySqlConnector.MySqlConnectionStringBuilder(Database.ParseMySql("root:p@ss:w@tcp(10.0.0.1:3307)/db?charset=utf8&tls=skip-verify"));
        Assert.Equal(("root", "p@ss:w", "10.0.0.1", 3307u, "db"), (my.UserID, my.Password, my.Server, my.Port, my.Database));
        var pg = new Npgsql.NpgsqlConnectionStringBuilder(Database.ParsePostgres("postgres://u:p%40@h:5433/d?sslmode=disable"));
        Assert.Equal(("u", "p@", "h", 5433, "d", Npgsql.SslMode.Disable), (pg.Username, pg.Password, pg.Host, pg.Port, pg.Database, pg.SslMode));
        pg = new(Database.ParsePostgres("host=h port=1 user=u password=p dbname=d sslmode=require"));
        Assert.Equal(("h", 1, "d"), (pg.Host, pg.Port, pg.Database));
        Assert.Contains("unknown driver", Assert.ThrowsAny<RuleGoException>(() => new Database("nope", "x", 0)).Message);
        Assert.Equal("Failure", (await Net.RunNode(new DbClientNode(), new() { ["driverName"] = "mysql", ["dsn"] = "root:root@tcp(127.0.0.1:1)/test" }, T.Msg("M", "{}"))).Relation);
        Assert.Equal("Failure", (await Net.RunNode(new DbClientNode(), new() { ["driverName"] = "postgres", ["dsn"] = "postgres://u:p@127.0.0.1:1/test" }, T.Msg("M", "{}"))).Relation);
    }
}

public class EmailTests
{
    [Fact]
    public async Task SendsToAllRecipients_WithHtmlBody()
    {
        var port = Net.Port();
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var lines = new ConcurrentQueue<string>();
        var server = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync();
            using var r = new StreamReader(c.GetStream());
            await using var w = new StreamWriter(c.GetStream()) { NewLine = "\r\n", AutoFlush = true };
            await w.WriteLineAsync("220 test");
            var inData = false;
            while (await r.ReadLineAsync() is { } line)
            {
                lines.Enqueue(line);
                if (inData) { if (line == ".") { inData = false; await w.WriteLineAsync("250 ok"); } continue; }
                if (line.StartsWith("EHLO")) { await w.WriteLineAsync("250-test"); await w.WriteLineAsync("250 AUTH PLAIN"); }
                else if (line.StartsWith("AUTH")) await w.WriteLineAsync("235 ok");
                else if (line == "DATA") { inData = true; await w.WriteLineAsync("354 go"); }
                else if (line == "QUIT") { await w.WriteLineAsync("221 bye"); return; }
                else await w.WriteLineAsync("250 ok");
            }
        }, TestContext.Current.CancellationToken);
        var r = await Net.RunNode(new SendEmailNode(), new()
        {
            ["smtpHost"] = "127.0.0.1", ["smtpPort"] = port, ["username"] = "u", ["password"] = "p",
            ["email"] = new Dict { ["from"] = "a@x.com", ["to"] = "b@x.com,${metadata.to}", ["cc"] = "c@x.com", ["bcc"] = "d@x.com", ["subject"] = "S ${msg.n}", ["body"] = "<b>hi ${msg.n}</b>" },
        }, T.Msg("M", """{"n":7}""", T.Md(("to", "e@x.com"))));
        Assert.True(r.Relation == "Success", r.Err?.ToString());
        await server;
        var all = string.Join('\n', lines);
        foreach (var a in (string[])["a", "b", "c", "d", "e"]) Assert.Contains($"<{a}@x.com>", all);
        Assert.Contains("Subject: S 7", all);
        Assert.Contains("<b>hi 7</b>", all);
        Assert.DoesNotContain("\nBcc:", all, StringComparison.OrdinalIgnoreCase);
        l.Stop();
        Assert.Equal("Failure", (await Net.RunNode(new SendEmailNode(), new() { ["smtpHost"] = "127.0.0.1", ["smtpPort"] = 1, ["email"] = new Dict { ["from"] = "a@x.com", ["to"] = "b@x.com" } }, T.Msg("M", "{}"))).Relation);
        Assert.Equal("to address can not empty", Assert.ThrowsAny<RuleGoException>(() => new SendEmailNode().Init(Net.Cfg(), [])).Message);
    }
}

/// <summary>Runs against a private, unprivileged sshd when one is installed.</summary>
public class SshTests
{
    private static System.Diagnostics.Process Start(string file, params string[] args) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;

    [Fact]
    public async Task RunsCommandsWithPrivateKey()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows() && File.Exists("/usr/sbin/sshd") && File.Exists("/usr/bin/ssh-keygen"), "sshd not installed");
        if (OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("rulego-ssh").FullName;
        foreach (var k in (string[])["host", "user"]) await Start("/usr/bin/ssh-keygen", "-q", "-t", "rsa", "-m", "PEM", "-N", "", "-f", $"{dir}/{k}").WaitForExitAsync(TestContext.Current.CancellationToken);
        File.Copy($"{dir}/user.pub", $"{dir}/auth");
        File.SetUnixFileMode($"{dir}/auth", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var port = Net.Port();
        File.WriteAllText($"{dir}/cfg", $"ListenAddress 127.0.0.1:{port}\nHostKey {dir}/host\nAuthorizedKeysFile {dir}/auth\nStrictModes no\nUsePAM no\nPasswordAuthentication no\nPidFile {dir}/pid\n");
        using var sshd = Start("/usr/sbin/sshd", "-D", "-e", "-f", $"{dir}/cfg");
        try
        {
            var end = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < end) { try { (await Net.Dial(port)).Dispose(); break; } catch (SocketException) { await Task.Delay(50, TestContext.Current.CancellationToken); } }
            Configuration C(string cmd, object? key = null) => new() { ["host"] = "127.0.0.1", ["port"] = port, ["username"] = Environment.UserName, ["password"] = "", ["certKeyFile"] = key ?? $"{dir}/user", ["cmd"] = cmd };
            var r = await Net.RunNode(new SshNode(), C("echo ${metadata.x}; echo err >&2"), T.Msg("M", "{}", T.Md(("x", "hello"))));
            Assert.True(r.Relation == "Success", r.Err?.ToString());
            Assert.Equal(DataTypes.Text, r.Msg.DataType);
            Assert.Contains("hello", r.Msg.GetData());
            Assert.Contains("err", r.Msg.GetData());
            r = await Net.RunNode(new SshNode(), C("echo out; exit 3", File.ReadAllText($"{dir}/user")), T.Msg("M", "{}"));
            Assert.Equal("Failure", r.Relation);
            Assert.Contains("status 3", r.Err!.Message);
            Assert.Contains("out", r.Msg.GetData());
        }
        finally { sshd.Kill(true); }
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task ValidatesConfiguration()
    {
        void Throws(string expected, Configuration c) => Assert.StartsWith(expected, Assert.ThrowsAny<RuleGoException>(() => new SshNode().Init(Net.Cfg(), c)).Message);
        Throws("ssh config can not empty", new() { ["host"] = "" });
        Throws("cmd can not empty", []);
        Throws("ssh password and certKeyFile are mutually exclusive", new() { ["certKeyFile"] = "x", ["cmd"] = "ls" });
        Throws("ssh: read private key file", new() { ["password"] = "", ["certKeyFile"] = "/no/such", ["cmd"] = "ls" });
        Throws("ssh: parse private key", new() { ["password"] = "", ["certKeyFile"] = "-----BEGIN RSA PRIVATE KEY-----\nbad\n-----END RSA PRIVATE KEY-----", ["cmd"] = "ls" });
        var r = await Net.RunNode(new SshNode(), new() { ["port"] = 1, ["cmd"] = "ls" }, T.Msg("M", "{}"));
        Assert.Equal("Failure", r.Relation);
    }

    /// <summary>OpenSSL's legacy encrypted PKCS#1 PEM (AES-128-CBC, MD5 key derivation).</summary>
    private static string EncryptedPem(System.Security.Cryptography.RSA rsa, string pass)
    {
        var iv = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
#pragma warning disable CA5351 // The legacy format being tested derives its key with MD5.
        var key = System.Security.Cryptography.MD5.HashData([.. Encoding.UTF8.GetBytes(pass), .. iv[..8]]);
#pragma warning restore CA5351
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        var body = Convert.ToBase64String(aes.EncryptCbc(rsa.ExportRSAPrivateKey(), iv), Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n");
        return $"-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,{Convert.ToHexString(iv)}\n\n{body}\n-----END RSA PRIVATE KEY-----\n";
    }

    /// <summary>ssh_node_test.go TestSshNodeParseSigner.</summary>
    [Fact]
    public void ParsesPlainAndEncryptedKeys()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var plain = rsa.ExportRSAPrivateKeyPem();
        var encrypted = EncryptedPem(rsa, "test-passphrase");
        var dir = Directory.CreateTempSubdirectory("rulego-sshkey").FullName;
        var path = Path.Combine(dir, "id_rsa");
        File.WriteAllText(path, plain);
        Assert.NotNull(SshNode.LoadKey(plain, ""));
        Assert.NotNull(SshNode.LoadKey(plain, "ignored"));
        Assert.NotNull(SshNode.LoadKey(path, ""));
        Assert.NotNull(SshNode.LoadKey(encrypted, "test-passphrase"));
        Assert.ThrowsAny<RuleGoException>(() => SshNode.LoadKey(encrypted, "wrong-passphrase"));
        Assert.Contains("password (used as passphrase)", Assert.ThrowsAny<RuleGoException>(() => SshNode.LoadKey(encrypted, "")).Message);
        Assert.Contains("read private key file", Assert.ThrowsAny<RuleGoException>(() => SshNode.LoadKey(Path.Combine(dir, "no-such-file"), "")).Message);
        Assert.Contains("parse private key", Assert.ThrowsAny<RuleGoException>(() => SshNode.LoadKey("-----BEGIN RSA PRIVATE KEY-----\ninvalid", "")).Message);
        Directory.Delete(dir, true);
    }
}
