using RuleGo.Components;
namespace RuleGo.Endpoints.Mqtt;

public sealed class MqttEndpoint : EndpointBase, ISharedNode, IComponentDef, ICategory, IConnectionStatus, IBorrower
{
    public const string TypeName = Keys.EndpointTypePrefix + "mqtt";

    private sealed class Request(MqttMessage m, string dataType) : MessageBase
    {
        public override byte[] Body() => m.Payload;
        public override string From() => m.Topic;
        public override string GetHeader(string key) => key == "topic" ? m.Topic : base.GetHeader(key);
        public override IEnumerable<KeyValuePair<string, string>> Headers() => [KeyValuePair.Create("topic", m.Topic)];
        protected override RuleMsg CreateMsg() => RuleMsg.FromBytes(0, m.Topic, dataType, new Metadata { ["topic"] = m.Topic }, m.Payload);
    }

    private sealed class Response(MqttClientWrapper client, string topic) : MessageBase
    {
        public override string From() => topic;
        public override void SetBody(byte[] body) => base.SetBody(body);
        internal void Publish(RuleMsg? msg, byte[] body)
        {
            string Get(string k) => msg?.Metadata.GetValue(k) is { Length: > 0 } v ? v : GetHeader(k);
            if (Get("responseTopic") is not { Length: > 0 } t) return;
            var qos = byte.TryParse(Get("responseQos"), out var q) ? q : (byte)0;
            _ = client.PublishAsync(t, qos, body).ContinueWith(x => Error = x.Exception?.InnerException, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    /// <summary>Publishes a response using the scoped message's metadata, which the shared transport cannot see.</summary>
    private sealed class PublishingOut(Response inner, RuleMsg? msg) : MessageBase
    {
        private RuleMsg? _msg = msg;
        public override string From() => inner.From();
        public override string GetHeader(string key) => inner.GetHeader(key);
        public override void SetHeader(string key, string value) => inner.SetHeader(key, value);
        public override RuleMsg? GetMsg() => _msg;
        public override void SetMsg(RuleMsg? m) => _msg = m;
        public override void SetBody(byte[] body) { base.SetBody(body); inner.Publish(_msg, body); }
    }

    private readonly SharedNode<MqttClientWrapper> _shared = new();
    private readonly Engine.GracefulShutdown _shutdown = new();
    private volatile bool _started;
    public MqttConfiguration Config { get; } = new() { Server = "127.0.0.1:1883" };
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new MqttEndpoint();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Server;

    public ComponentForm Def() => new()
    {
        Desc = "MQTT client endpoint: connects to an MQTT broker, subscribes to topics (supports + / # wildcards), and processes each incoming message",
        RouterForm = new() { From = new() { Path = new() { Name = "path", Type = "string", Label = "Topic", Required = true,
            Desc = "MQTT topic filter to subscribe; supports wildcards + (single level, e.g. sensors/+/temp) and # (multi level, e.g. sensors/#), e.g. devices/msg" } } },
    };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        MqttConfiguration.NormalizeKeys(configuration);
        if (configuration.GetValueOrDefault("maxReconnectInterval") is { } v && Cast.ToInt64(v) is not 0 and var seconds) configuration["maxReconnectInterval"] = $"{seconds}s";
        Maps.Decode(configuration, Config);
        Logger = ruleConfig.Logger;
        // A broker that is down at deploy time must not fail the chain; Start retries.
        _shared.Init(ruleConfig, Type, Config.Server, true, () => MqttClientWrapper.ConnectAsync(Config, TimeSpan.FromSeconds(4)).GetAwaiter().GetResult(), c => c.Dispose(), softFail: true);
        _shared.InitFailRetryInterval = TimeSpan.FromSeconds(1);
        _shared.BindChain(configuration, register: false);
    }

    public object? GetInstance() => _shared.Get();
    public StatusInfo ConnectionStatus() => _shared.Instance is { } c ? c.IsConnected ? new(NodeStatus.Connected) : new(NodeStatus.Reconnecting, "connection lost") : _shared.ConnectionStatus();

    public override string AddRouter(Router router, params object?[] args)
    {
        EnsureRouterId(router);
        RouterStorage[router.Id] = router;
        if (_started) Subscribe(_shared.Get(), router).GetAwaiter().GetResult();
        return router.Id;
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        if (!RouterStorage.TryRemove(routerId, out var r)) throw new RuleGoException($"router: {routerId} not found");
        try { _shared.Get().UnregisterHandlerAsync(r.FromPath).GetAwaiter().GetResult(); } catch (RuleGoException) { }
    }

    public override async Task StartAsync()
    {
        if (_started) return;
        var client = _shared.Get();
        foreach (var r in RouterStorage.Values) await Subscribe(client, r).ConfigureAwait(false);
        _started = true;
    }

    internal static string ResolveDataType(string configured, byte[] body) => configured.Trim().ToUpperInvariant() switch
    {
        DataTypes.Json => DataTypes.Json,
        DataTypes.Text => DataTypes.Text,
        DataTypes.Binary => DataTypes.Binary,
        _ => GoJson.TryParse(Encoding.UTF8.GetString(body), out _) ? DataTypes.Json : DataTypes.Text,
    };

    private Task Subscribe(MqttClientWrapper client, Router router) => client.RegisterHandlerAsync(router.FromPath, Config.Qos, async m =>
    {
        if (_shutdown.IsShuttingDown) return;
        _shutdown.Increment();
        try
        {
            var response = new Response(client, m.Topic);
            await DoProcessAsync(_shutdown.ShutdownContext, router, new Exchange(new Request(m, ResolveDataType(Config.DataType, m.Payload)), new OutAdapter(response))).ConfigureAwait(false);
        }
        catch (Exception e) { Logger?.Error($"mqtt endpoint handler err :{e}"); }
        finally { _shutdown.Decrement(); }
    });

    private sealed class OutAdapter(Response inner) : MessageBase, IScopedOut
    {
        public override string From() => inner.From();
        public override string GetHeader(string key) => inner.GetHeader(key);
        public override void SetHeader(string key, string value) => inner.SetHeader(key, value);
        public override void SetBody(byte[] body) { base.SetBody(body); inner.Publish(GetMsg(), body); }
        public IMessage Scope(RuleMsg msg) => new PublishingOut(inner, msg);
    }

    public override void Destroy()
    {
        if (!_shutdown.BeginShutdown()) return;
        _shutdown.ForceStop();
        // A borrowed connection stays open for other users; only this endpoint's subscriptions end.
        if (_shared.IsBorrower) foreach (var id in RouterStorage.Keys) { try { RemoveRouter(id); } catch (RuleGoException) { } }
        _shared.Close();
        base.Destroy();
    }
}
