using RuleGo.Engine;
namespace RuleGo.Endpoints;

public sealed class EndpointRegistry
{
    private readonly RuleComponentRegistry _registry = new();
    public static EndpointRegistry Default { get; } = new();

    static EndpointRegistry()
    {
        Default.Register(new Rest.RestEndpoint());
        Default.Register(new Schedule.ScheduleEndpoint());
        Default.Register(new Mqtt.MqttEndpoint());
        Default.Register(new Net.NetEndpoint());
        Default.Register(new Net.NetClientEndpoint());
        Default.Register(new WebSocket.WebSocketEndpoint());
        Default.Register(new WebSocket.WebSocketClientEndpoint());
        Default.RegisterAlias(WebSocket.WebSocketEndpoint.TypeName, "websocket", "ws");
        Default.RegisterAlias(Mqtt.MqttEndpoint.TypeName, "mqtt");
        Default.RegisterAlias(Net.NetEndpoint.TypeName, "net", "tcp");
        Default.RegisterAlias(Rest.RestEndpoint.TypeName, "rest", "http");
        Default.RegisterAlias(Schedule.ScheduleEndpoint.TypeName, "schedule", "timer");
    }

    public void Register(IEndpoint endpoint) => _registry.Register(endpoint);
    public void RegisterAlias(string primary, params string[] aliases) => _registry.RegisterAlias(primary, aliases);
    public void Unregister(string type) => _registry.Unregister(type);
    public ComponentFormList GetComponentForms() => _registry.GetComponentForms();

    public IEndpoint New(string type, Config config, Configuration? configuration = null)
    {
        var ep = _registry.NewNode(type) as IEndpoint ?? throw new RuleGoException($"{type} not type of Net");
        ep.Init(config, configuration ?? []);
        return ep;
    }
}

/// <summary>An endpoint defined by DSL: hot-reloadable, and retried in the background when it cannot start.</summary>
public sealed class DynamicEndpoint : IDynamicEndpoint, INodeCtx, IConnectionStatus, IDisposable
{
    internal static TimeSpan StartRetryInterval = TimeSpan.FromSeconds(2), StartRetryMaxInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private Process[] _interceptors = [];
    private IEndpoint? _endpoint;
    private CancellationTokenSource? _retry;
    private Task _retryTask = Task.CompletedTask;
    private volatile bool _started;
    private string? _startError;

    public string Id { get; private set; } = "";
    public Config Config { get; set; } = new();
    public Action<Router>? RouterOptions { get; set; }
    public bool Restart { get; set; }
    public IChainCtx? ChainCtx { get; set; }
    public RuleChain? RuleChain { get; set; }
    public bool DeferredRouters { get; set; }
    public EndpointDsl Definition { get; private set; } = new();
    public IEndpoint? Target => _endpoint;

    public static DynamicEndpoint FromDsl(string dsl, params Action<IDynamicEndpoint>[] opts)
    {
        if (string.IsNullOrEmpty(dsl)) throw new RuleGoException("def cannot be nil");
        return FromDef(GoJson.Deserialize<EndpointDsl>(dsl), opts);
    }

    public static DynamicEndpoint FromDef(EndpointDsl def, params Action<IDynamicEndpoint>[] opts)
    {
        var e = new DynamicEndpoint();
        e.ReloadFromDef(def, opts);
        return e;
    }

    private IEndpoint Ep => _endpoint ?? throw new RuleGoException("endpoint not initialized");
    public string Type => _endpoint?.Type ?? "";
    public INode New() => Ep.New();
    public void Init(Config ruleConfig, Configuration configuration) => Ep.Init(ruleConfig, configuration);
    public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => Ep.OnMsgAsync(ctx, msg);
    public void SetId(string id) => Id = id;
    public void SetOnEvent(OnEvent? onEvent) { _onEvent = onEvent; _endpoint?.SetOnEvent(onEvent); }
    private OnEvent? _onEvent;
    public void SetInterceptors(params Process[] interceptors) => _interceptors = interceptors;
    public void AddInterceptors(params Process[] interceptors) { _interceptors = [.. _interceptors, .. interceptors]; Ep.AddInterceptors(interceptors); }
    public string AddRouter(Router router, params object?[] args) => Ep.AddRouter(router, args);
    public string Dsl() => GoJson.Serialize(Definition);
    public bool IsDebugMode => false;
    public RuleNodeId GetNodeId() => new(Id, ComponentType.Endpoint);
    public void ReloadSelf(string def) => Reload(def);
    public INodeCtx? GetNodeById(RuleNodeId nodeId) => null;

    public void Reload(string dsl, params Action<IDynamicEndpoint>[] opts) => ReloadFromDef(string.IsNullOrEmpty(dsl) ? Definition : GoJson.Deserialize<EndpointDsl>(dsl), opts);

    public void ReloadFromDef(EndpointDsl def, params Action<IDynamicEndpoint>[] opts)
    {
        Restart = false;
        Config = RuleEngine.NewConfig(c => c.Pool = new WorkerPool());
        foreach (var o in opts) o(this);
        if (_endpoint is null) Create(def); else Update(def);
    }

    /// <summary>The definition's configuration plus the owning chain, its context and (when named) the definition itself.</summary>
    private Configuration EndpointConfiguration(EndpointDsl def)
    {
        var configuration = def.Configuration?.Copy() ?? [];
        if (RuleChain is not null) configuration[Keys.RuleChainDefinition] = RuleChain;
        if (def.Id.Length > 0) configuration[Keys.SelfDefinition] = def;
        if (ChainCtx is not null) configuration[Keys.ChainCtx] = ChainCtx;
        return configuration;
    }

    private static Process Processor(Processors from, string name) => from.Get(name) ?? throw new RuleGoException("processor not found: " + name);

    private void Create(EndpointDsl def)
    {
        var ep = EndpointRegistry.Default.New(def.Type, Config, EndpointConfiguration(def));
        _endpoint = ep;
        ep.SetOnEvent(_onEvent);
        Definition = def;
        if (Id.Length == 0) Id = def.Id.Length > 0 ? def.Id : ep.Id;
        ep.AddInterceptors(_interceptors);
        if (!DeferredRouters) foreach (var r in def.Routers?.ToArray() ?? []) AddRouterFromDef(r);
        foreach (var p in def.Processors ?? []) ep.AddInterceptors(Processor(Processors.In, p));
        if (Restart) StartAsync().GetAwaiter().GetResult();
    }

    private static string Json(object? o) => GoJson.Serialize(o);

    /// <summary>A change of type, configuration or processors (or a requested restart) rebuilds the endpoint; otherwise only changed routers are swapped.</summary>
    private void Update(EndpointDsl def)
    {
        if (Restart || NeedsRebuild(Definition, def)) Rebuild(def);
        else
        {
            SyncRouters(Definition.Routers ?? [], def.Routers ?? []);
            Definition = def;
        }
    }

    private static bool NeedsRebuild(EndpointDsl old, EndpointDsl def) =>
        old.Type != def.Type || Json(old.Configuration) != Json(def.Configuration) || Json(old.Processors) != Json(def.Processors);

    private void Rebuild(EndpointDsl def)
    {
        CancelRetry();
        _started = false;
        _endpoint!.Destroy();
        _endpoint = null;
        Restart = true;
        Create(def);
    }

    /// <summary>Removes routers that are gone and (re)adds those that are new or changed.</summary>
    private void SyncRouters(List<RouterDsl> oldList, List<RouterDsl> newList)
    {
        var oldRouters = oldList.ToDictionary(r => r.Id);
        var newRouters = newList.ToDictionary(r => r.Id);
        foreach (var r in oldRouters.Values.Where(r => !newRouters.ContainsKey(r.Id))) RemoveRouter(r.Id, [.. r.Params ?? []]);
        foreach (var r in newRouters.Values)
            if (!oldRouters.TryGetValue(r.Id, out var o) || Json(o) != Json(r)) AddRouterFromDef(r);
    }

    public void ApplyRouters()
    {
        _ = Ep;
        foreach (var r in Definition.Routers?.ToArray() ?? []) AddRouterFromDef(r);
        DeferredRouters = false;
    }

    public void AddOrReloadRouter(string dsl, params Action<IDynamicEndpoint>[] opts)
    {
        AddRouterFromDef(GoJson.Deserialize<RouterDsl>(dsl));
        Restart = false;
        foreach (var o in opts) o(this);
        if (Restart) Update(Definition);
    }

    public void RemoveRouter(string routerId, params object?[] args)
    {
        lock (_lock)
        {
            try { Ep.RemoveRouter(routerId, args); }
            catch (RuleGoException) { return; }
            Definition.Routers?.RemoveAll(r => r.Id == routerId);
        }
    }

    public string AddRouterFromDef(RouterDsl dsl)
    {
        RemoveRouter(dsl.Id, [.. dsl.Params ?? []]);
        lock (_lock)
        {
            dsl.Id = Ep.AddRouter(BuildRouter(dsl), [.. dsl.Params ?? []]);
            var routers = Definition.Routers ??= [];
            routers.RemoveAll(r => ReferenceEquals(r, dsl) || r.Id == dsl.Id);
            routers.Add(dsl);
            return dsl.Id;
        }
    }

    /// <summary>A router from its definition: From with its processors, then To (when it has a path) with its own.</summary>
    private Router BuildRouter(RouterDsl dsl)
    {
        var router = new Router { Definition = dsl, Id = dsl.Id, Config = Config };
        RouterOptions?.Invoke(router);
        var from = router.From(dsl.From.Path, dsl.From.Configuration);
        foreach (var p in dsl.From.Processors ?? []) from.Process(Processor(Processors.In, p));
        if (dsl.To.Path.Length == 0) return router;
        var to = from.To(dsl.To.Path, dsl.To.Configuration);
        foreach (var p in dsl.To.Processors ?? []) to.Process(Processor(Processors.Out, p));
        to.Wait(dsl.To.Wait);
        return router;
    }

    /// <summary>Never fails on a transport error; it retries in the background with back-off instead.</summary>
    public async Task StartAsync()
    {
        var ep = Ep;
        try { await ep.StartAsync().ConfigureAwait(false); _started = true; }
        catch (Exception e) { ArmRetry(ep, e); }
    }

    private void ArmRetry(IEndpoint ep, Exception err)
    {
        Config.Logger?.Warn($"endpoint:{Id} start failed:{err.Message}, retrying in background");
        lock (_lock)
        {
            _startError = err.Message;
            if (_retry is not null) return;
            var cts = _retry = new();
            _retryTask = Task.Run(async () =>
            {
                // The loop owns its token source. Whoever ends it (success here, or CancelRetry) clears _retry under the
                // lock first, so nobody cancels it after this dispose.
                using var owned = cts;
                var interval = StartRetryInterval;
                while (true)
                {
                    try { await Task.Delay(interval, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        await ep.StartAsync().ConfigureAwait(false);
                        lock (_lock) { _startError = null; _retry = null; }
                        _started = true;
                        Config.Logger?.Info($"endpoint:{Id} start retry succeeded");
                        return;
                    }
                    catch (Exception e)
                    {
                        lock (_lock) _startError = e.Message;
                        Config.Logger?.Warn($"endpoint:{Id} start retry failed:{e.Message}");
                        interval = interval * 1.5 < StartRetryMaxInterval ? interval * 1.5 : StartRetryMaxInterval;
                    }
                }
            });
        }
    }

    private void CancelRetry()
    {
        Task t;
        lock (_lock) { _retry?.Cancel(); _retry = null; t = _retryTask; }
        t.GetAwaiter().GetResult();
        // A retry that was mid-attempt may have recorded its error after the cancel; clear it only once it has stopped.
        lock (_lock) _startError = null;
    }

    public void Destroy()
    {
        CancelRetry();
        _started = false;
        _endpoint?.Destroy();
    }

    /// <summary>Same as <see cref="Destroy"/>; calling it again is harmless.</summary>
    public void Dispose() => Destroy();

    public StatusInfo ConnectionStatus()
    {
        lock (_lock) if (_startError is { } err) return new(NodeStatus.Reconnecting, err);
        return _endpoint is IConnectionStatus s ? s.ConnectionStatus() : _endpoint is not null && _started ? new(NodeStatus.Connected) : default;
    }
}

public sealed class EndpointPool
{
    private readonly ConcurrentDictionary<string, IDynamicEndpoint> _entries = new();
    public static EndpointPool Default { get; } = new();
    public IEnumerable<KeyValuePair<string, IDynamicEndpoint>> Entries => _entries;

    public IDynamicEndpoint New(string id, string dsl, params Action<IDynamicEndpoint>[] opts)
    {
        if (_entries.TryGetValue(id, out var existing)) return existing;
        var e = DynamicEndpoint.FromDsl(dsl, id.Length > 0 ? [.. opts, x => x.SetId(id)] : opts);
        if (_entries.TryAdd(e.Id, e)) return e;
        e.Destroy();
        return _entries[e.Id];
    }

    public IDynamicEndpoint? Get(string id) => _entries.GetValueOrDefault(id);
    public void Del(string id) { if (_entries.TryRemove(id, out var e)) e.Destroy(); }
    public void Stop() { foreach (var id in _entries.Keys) Del(id); }
    public void Reload(params Action<IDynamicEndpoint>[] opts) { foreach (var e in _entries.Values) e.Reload("", opts); }
}
