using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RuleGo.Components.External;
namespace RuleGo.Tests.Endpoints;

/// <summary>
/// Many messages at once for a node whose connection is not open. The messages must not hold the pool threads the
/// connect needs to finish.
/// </summary>
public class ConnectBurstTests
{
    private const int Burst = 200;

    /// <summary>Accepts and answers on threads of its own, so a starved thread pool cannot be what stalls it.</summary>
    private sealed class ThreadServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<Socket> _accepted = new();
        private int _heard, _ended;
        public int Port { get; }
        public int Connections => _accepted.Count;
        /// <summary>Connections that have sent something, and those the peer has closed.</summary>
        public int Heard => Volatile.Read(ref _heard);
        public int Ended => Volatile.Read(ref _ended);

        /// <param name="handshake">Answers a new connection; null leaves it unanswered.</param>
        public ThreadServer(Action<Socket>? handshake)
        {
            _listener.Start(Burst);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Start(() =>
            {
                while (true)
                {
                    var s = _listener.AcceptSocket();
                    _accepted.Enqueue(s);
                    Start(() => { handshake?.Invoke(s); Drain(s); });
                }
            });
        }

        private static void Start(Action run) => new Thread(() => { try { run(); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } }) { IsBackground = true }.Start();

        private void Drain(Socket s)
        {
            var b = new byte[65536];
            try
            {
                if (s.Receive(b) > 0) Interlocked.Increment(ref _heard);
                while (s.Receive(b) > 0) { }
            }
            finally { Interlocked.Increment(ref _ended); }
        }

        /// <summary>Resets every connection, so the peer's next write fails.</summary>
        public void Drop() { foreach (var s in _accepted) { s.LingerState = new LingerOption(true, 0); s.Dispose(); } }
        public void Dispose() { _listener.Stop(); foreach (var s in _accepted) s.Dispose(); }
    }

    private static readonly TimeSpan HandshakeDelay = TimeSpan.FromMilliseconds(100);

    private static void AnswerWs(Socket s)
    {
        var request = "";
        var b = new byte[4096];
        while (!request.Contains("\r\n\r\n", StringComparison.Ordinal)) request += Encoding.ASCII.GetString(b, 0, s.Receive(b));
        var key = request.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
#pragma warning disable CA5350 // RFC 6455 prescribes SHA-1 here
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
        Thread.Sleep(HandshakeDelay);
        s.Send(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
    }

    private static void AnswerMqtt(Socket s)
    {
        var b = new byte[4096];
        var n = s.Receive(b);
        var version = b[b.AsSpan(0, n).IndexOf("MQTT"u8) + 4];
        Thread.Sleep(HandshakeDelay);
        s.Send(version == 5 ? [0x20, 3, 0, 0, 0] : [0x20, 2, 0, 0]);
    }

    private static ThreadServer Server(string type) => new(type switch { "ws" => AnswerWs, "mqttClient" => AnswerMqtt, _ => null });

    private static Dict Settings(string type, int port) => type switch
    {
        "ws" => new() { ["server"] = $"ws://127.0.0.1:{port}/", ["heartbeatInterval"] = 0 },
        "mqttClient" => new() { ["server"] = $"127.0.0.1:{port}", ["topic"] = "/a", ["qos"] = 0 },
        _ => new() { ["server"] = $"127.0.0.1:{port}", ["heartbeatInterval"] = 0 },
    };

    private static string Node(string id, string type, Dict settings) => GoJson.Serialize(new Dict { ["id"] = id, ["type"] = type, ["configuration"] = settings });

    /// <summary>Sends the burst from pool threads and returns how each message ended; fewer than sent means some were still waiting.</summary>
    private static async Task<List<string>> Send(IRuleEngine e, params RuleContextOption[] opts)
    {
        var ends = new ConcurrentQueue<string>();
        for (var i = 0; i < Burst; i++)
            ThreadPool.QueueUserWorkItem(_ => e.OnMsg(T.Msg("M", "{}"), [.. opts, Options.OnEnd((_, _, err, r) => ends.Enqueue(err is null ? r : $"{r}: {err.Message}"))]));
        var end = Environment.TickCount64 + 10_000;
        while (ends.Count < Burst && Environment.TickCount64 < end) await Task.Delay(20, TestContext.Current.CancellationToken);
        return [.. ends];
    }

    private static void AssertAllSucceeded(List<string> ends)
    {
        Assert.Equal([], ends.Where(r => r != "Success").Distinct());
        Assert.Equal(Burst, ends.Count);
    }

    [Theory]
    [InlineData("net")]
    [InlineData("ws")]
    [InlineData("mqttClient")]
    public async Task BeforeTheFirstConnection_AllAreSentOverOne(string type)
    {
        using var server = Server(type);
        var e = T.New(T.Id(), T.Chain("burst", [Node("n", type, Settings(type, server.Port))], []), Net.Cfg());
        AssertAllSucceeded(await Send(e));
        Assert.Equal(1, server.Connections);
        T.Del(e.Id);
    }

    [Theory]
    [InlineData("net")]
    [InlineData("ws")]
    [InlineData("mqttClient")]
    public async Task ThroughAPooledNodeNotYetConnected_AllAreSentOverOne(string type)
    {
        using var server = Server(type);
        var pool = new NodePool();
        var config = Net.Cfg(c => c.NodePool = pool);
        pool.Config = config;
        pool.NewFromRuleNode(new RuleNode { Id = "shared", Type = type, Configuration = new(Settings(type, server.Port)) });
        var borrower = Settings(type, 0);
        borrower["server"] = "ref://shared";
        var e = T.New(T.Id(), T.Chain("burst", [Node("n", type, borrower)], []), config);
        AssertAllSucceeded(await Send(e));
        Assert.Equal(1, server.Connections);
        T.Del(e.Id);
        pool.Stop();
    }

    [Fact]
    public async Task ThroughAChainNodeNotYetConnected_AllAreSentOverOne()
    {
        using var server = Server("mqttClient");
        var borrower = Settings("mqttClient", 0);
        borrower["server"] = "ref://src";
        var e = T.New(T.Id(), T.Chain("burst", [Node("src", "mqttClient", Settings("mqttClient", server.Port)), Node("n", "mqttClient", borrower)], []), Net.Cfg());
        AssertAllSucceeded(await Send(e, Options.StartNode("n")));
        Assert.Equal(1, server.Connections);
        T.Del(e.Id);
    }

    [Fact]
    public async Task Net_AfterTheServerDroppedTheConnection_AllShareOneReconnect()
    {
        using var server = Server("net");
        var e = T.New(T.Id(), T.Chain("burst", [Node("n", "net", Settings("net", server.Port))], []), Net.Cfg());
        Assert.Equal("Success", (await T.Run(e, T.Msg("M", "{}"))).Relation);
        await T.Until(() => server.Connections == 1);
        server.Drop();
        await Task.Delay(200, TestContext.Current.CancellationToken); // the reset arrives
        AssertAllSucceeded(await Send(e));
        Assert.Equal(2, server.Connections);
        T.Del(e.Id);
    }

    [Theory]
    [InlineData("ws")]
    [InlineData("mqttClient")]
    public async Task DestroyWhileConnecting_FailsTheWaitingMessageAndHangsUp(string type)
    {
        using var server = new ThreadServer(null); // accepts, never answers
        INode node = type == "ws" ? new WsNode() : new MqttClientNode();
        node.Init(Net.Cfg(), new(Settings(type, server.Port)));
        var waiting = Task.Factory.StartNew(() => Net.RunNode(node, T.Msg("M", "{}")), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await T.Until(() => server.Heard == 1); // the handshake has been sent; before that .NET may keep a bare connection for reuse
        var destroy = Task.Factory.StartNew(node.Destroy, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await destroy.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("Failure", (await waiting.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)).Relation);
        await T.Until(() => server.Ended == 1, 3000);
    }
}
