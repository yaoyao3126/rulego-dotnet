using System.Buffers;
using System.Security.Cryptography.X509Certificates;
using MQTTnet;
using MQTTnet.Protocol;
namespace RuleGo.Utils;

public sealed class MqttConfiguration
{
    [Field("Server", "MQTT broker address, format host:port, e.g. 127.0.0.1:1883", Required = true, Ref = "primary")] public string Server { get; set; } = "";
    [Field("Username", "MQTT authentication username", Ref = "shared")] public string Username { get; set; } = "";
    [Field("Password", "MQTT authentication password", Ref = "shared")] public string Password { get; set; } = "";
    [Field("Max Reconnect Interval", "Max reconnection interval, e.g. 10s, 1m")] public TimeSpan MaxReconnectInterval { get; set; }
    [JsonName("qos"), Field("QoS", "QoS level: 0(at most once), 1(at least once), 2(exactly once)")] public byte Qos { get; set; }
    [Field("Clean Session", "Whether to clear previous session state")] public bool CleanSession { get; set; }
    [JsonName("clientId"), Field("Client ID", "MQTT client unique identifier, default is random")] public string ClientId { get; set; } = "";
    [JsonName("caFile"), Field("CA File", "CA certificate file path for TLS", Ref = "shared")] public string CaFile { get; set; } = "";
    [Field("Cert File", "TLS client certificate file path", Ref = "shared")] public string CertFile { get; set; } = "";
    [Field("Cert Key File", "TLS client private key file path", Ref = "shared")] public string CertKeyFile { get; set; } = "";
    [Field("Data Type", "empty = auto (JSON if payload is valid JSON, else TEXT); BINARY for binary device streams, TEXT to force text",
        Component = """{"type":"select","clearable":true,"options":[{"label":"","value":""},{"label":"JSON","value":"JSON"},{"label":"TEXT","value":"TEXT"},{"label":"BINARY","value":"BINARY"}]}""")]
    public string DataType { get; set; } = "";

    /// <summary>Maps legacy key spellings to the current ones.</summary>
    public static void NormalizeKeys(Configuration c)
    {
        foreach (var (old, key) in (ReadOnlySpan<(string, string)>)[("qOS", "qos"), ("clientID", "clientId"), ("cAFile", "caFile")])
            if (!c.ContainsKey(key) && c.TryGetValue(old, out var v)) c[key] = v;
    }
}

public sealed record MqttMessage(string Topic, byte[] Payload);

/// <summary>MQTT connection that resubscribes its handlers after every reconnect.</summary>
public sealed class MqttClientWrapper : IDisposable
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly MqttClientOptions _options;
    private readonly TimeSpan _maxReconnect;
    private readonly ConcurrentDictionary<string, (byte Qos, Func<MqttMessage, Task> Handle)> _handlers = new();
    private readonly CancellationTokenSource _closed = new();

    public bool IsConnected => _client.IsConnected;

    private MqttClientWrapper(MqttConfiguration c)
    {
        _maxReconnect = c.MaxReconnectInterval > TimeSpan.Zero ? c.MaxReconnectInterval : TimeSpan.FromMinutes(1);
        _options = Options(c);
        _client.ApplicationMessageReceivedAsync += OnMessage;
        _client.DisconnectedAsync += e => { if (!_closed.IsCancellationRequested) _ = ReconnectAsync(); return Task.CompletedTask; };
    }

    /// <summary>MQTT 3.1.1 over TCP; a random "rulego/" client id when none is set; TLS for ssl:// style servers or any certificate file.</summary>
    private static MqttClientOptions Options(MqttConfiguration c)
    {
        var (host, port, tls) = ParseServer(c.Server);
        var b = new MqttClientOptionsBuilder().WithTcpServer(host, port).WithCleanSession(c.CleanSession).WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
            .WithClientId(c.ClientId.Length > 0 ? c.ClientId : "rulego/" + Str.RandomStr(8));
        if (c.Username.Length > 0) b.WithCredentials(c.Username, c.Password);
        if (tls || c.CaFile.Length > 0 || c.CertFile.Length > 0 || c.CertKeyFile.Length > 0) WithTls(b, c);
        return b.Build();
    }

    /// <summary>A client certificate when both its files are set, and a private trust chain when a CA file is.</summary>
    private static void WithTls(MqttClientOptionsBuilder b, MqttConfiguration c)
    {
        try
        {
            b.WithTlsOptions(o =>
            {
                o.UseTls();
                if (c.CertFile.Length > 0 && c.CertKeyFile.Length > 0) o.WithClientCertificates([Certificates.LoadPem(c.CertFile, c.CertKeyFile)]);
                if (c.CaFile.Length > 0) o.WithTrustChain(TrustChain(c.CaFile));
            });
        }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException)
        {
            throw new RuleGoException($"error loading mqtt certificate files,ca_cert={c.CaFile},tls_cert={c.CertFile},tls_key={c.CertKeyFile}", e);
        }
    }

    private static X509Certificate2Collection TrustChain(string caFile)
    {
        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(caFile);
        return roots;
    }

    internal static (string Host, int Port, bool Tls) ParseServer(string server)
    {
        var tls = false;
        var i = server.IndexOf("://", StringComparison.Ordinal);
        if (i >= 0) { tls = server[..i] is "ssl" or "tls" or "mqtts" or "tcps"; server = server[(i + 3)..]; }
        var c = server.LastIndexOf(':');
        return c > 0 && int.TryParse(server.AsSpan(c + 1), out var port) ? (server[..c].Trim('[', ']'), port, tls) : (server, tls ? 8883 : 1883, tls);
    }

    public static async Task<MqttClientWrapper> ConnectAsync(MqttConfiguration config, TimeSpan timeout, CancellationToken ct = default)
    {
        var w = new MqttClientWrapper(config);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var delay = TimeSpan.FromSeconds(2);
        while (true)
        {
            try { await w._client.ConnectAsync(w._options, cts.Token).ConfigureAwait(false); return w; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (cts.IsCancellationRequested) { w.Dispose(); throw Errors.ContextDeadlineExceeded; }
                try { await Task.Delay(delay, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { w.Dispose(); throw Errors.ContextDeadlineExceeded; }
                delay = delay * 1.5 < w._maxReconnect ? delay * 1.5 : w._maxReconnect;
            }
        }
    }

    private int _reconnecting;

    private async Task ReconnectAsync()
    {
        if (Interlocked.Exchange(ref _reconnecting, 1) == 1) return;
        try
        {
            var delay = TimeSpan.FromSeconds(1);
            while (!_closed.IsCancellationRequested && !_client.IsConnected)
            {
                try
                {
                    await Task.Delay(delay, _closed.Token).ConfigureAwait(false);
                    await _client.ConnectAsync(_options, _closed.Token).ConfigureAwait(false);
                    foreach (var (topic, h) in _handlers) await SubscribeAsync(topic, h.Qos).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
                catch (Exception) { delay = delay * 2 < _maxReconnect ? delay * 2 : _maxReconnect; }
            }
        }
        finally { Volatile.Write(ref _reconnecting, 0); }
    }

    private async Task OnMessage(MqttApplicationMessageReceivedEventArgs e)
    {
        var m = new MqttMessage(e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray());
        foreach (var (filter, h) in _handlers)
            if (MqttTopicFilterComparer.Compare(m.Topic, filter) == MqttTopicFilterCompareResult.IsMatch) await h.Handle(m).ConfigureAwait(false);
    }

    private Task<MqttClientSubscribeResult> SubscribeAsync(string topic, byte qos) =>
        _client.SubscribeAsync(new MqttClientFactory().CreateSubscribeOptionsBuilder().WithTopicFilter(topic, (MqttQualityOfServiceLevel)qos).Build(), _closed.Token);

    public async Task RegisterHandlerAsync(string topic, byte qos, Func<MqttMessage, Task> handle)
    {
        _handlers[topic] = (qos, handle);
        if (_client.IsConnected) await SubscribeAsync(topic, qos).ConfigureAwait(false);
    }

    public async Task UnregisterHandlerAsync(string topic)
    {
        if (!_handlers.TryRemove(topic, out _) || !_client.IsConnected) return;
        await _client.UnsubscribeAsync(new MqttClientFactory().CreateUnsubscribeOptionsBuilder().WithTopicFilter(topic).Build(), _closed.Token).ConfigureAwait(false);
    }

    public async Task PublishAsync(string topic, byte qos, byte[] data)
    {
        if (!_client.IsConnected) throw new RuleGoException("MQTT client is not connected");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos).WithPayload(data).Build(), cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw new RuleGoException("publish timeout after 5 seconds"); }
        catch (Exception e) when (e is not RuleGoException) { throw new RuleGoException(e.Message, e); }
    }

    public void Dispose()
    {
        if (_closed.IsCancellationRequested) return;
        _closed.Cancel();
        try { if (_client.IsConnected) _client.DisconnectAsync(new MqttClientDisconnectOptions()).Wait(500); } catch (AggregateException) { }
        _client.Dispose();
    }
}
