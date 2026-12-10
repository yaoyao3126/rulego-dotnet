using RuleGo.Engine;
namespace RuleGo.Endpoints;

/// <summary>A route: where a message comes from, how it is processed, and which chain or component receives it.</summary>
public sealed class Router
{
    private volatile bool _disabled;
    public Config Config { get; set; } = RuleEngine.NewConfig();
    public IRuleEnginePool RuleEnginePool { get; set; } = Engine.RuleEnginePool.Default;
    public Func<Exchange, IRuleEnginePool>? RuleEnginePoolFunc { get; set; }
    public Func<Context, Exchange, Context?>? ContextFunc { get; set; }
    public RouterDsl? Definition { get; set; }
    public string Id { get; set; } = "";
    public From? FromFlow { get; private set; }
    public object?[] Params { get; set; } = [];
    public Exception? Err { get; internal set; }
    public bool IsDisabled => _disabled;

    public Router Disable(bool disable) { _disabled = disable; return this; }
    public string FromPath => FromFlow?.Path ?? "";

    public From From(string path, params Configuration?[] configs)
    {
        var c = new Configuration();
        foreach (var item in configs) foreach (var (k, v) in item ?? []) c[k] = v;
        return FromFlow = new(this, path, c);
    }

    public IRuleEnginePool GetPool(Exchange exchange) => RuleEnginePoolFunc?.Invoke(exchange) ?? RuleEnginePool;
}

public sealed class From(Router router, string path, Configuration config)
{
    private readonly List<Process> _processes = [];
    public string Path => path;
    public Configuration Configuration => config;
    public IReadOnlyList<Process> Processes => _processes;
    public To? ToFlow { get; private set; }
    public Router End() => router;
    public From Process(Process p) { _processes.Add(p); return this; }
    public From Transform(Process p) => Process(p);
    public bool ExecuteProcess(Exchange exchange) => _processes.TrueForAll(p => p(router, exchange));

    /// <summary>Targets "chainId[:nodeId]", "chain:chainId" or "component:type". Failures are reported on the router.</summary>
    public To To(string to, params Configuration?[] configs)
    {
        var c = new Configuration();
        foreach (var item in configs) foreach (var (k, v) in item ?? []) c[k] = v;
        var type = to.Split(':')[0];
        var flow = ToFlow = new(router, to, c) { HasVars = Str.CheckHasVar(to) };
        if (!ExecutorFactory.Default.TryNew(type, out var executor)) { flow.Executor = new ChainExecutor(); return flow; }
        if (flow.HasVars && !executor.SupportsPathVariables) { router.Err = new RuleGoException($"executor={type}, path not support variables"); return flow; }
        if (!to.Contains(':')) { router.Err = new RuleGoException($"executor={type}, missing path after executor type: {to}"); return flow; }
        flow.Path = to[(type.Length + 1)..].Trim();
        c["_path"] = flow.Path;
        try { executor.Init(router.Config, c); flow.Executor = executor; }
        catch (Exception e) { router.Err = e; }
        return flow;
    }

    public To ToComponent(INode node) => ToFlow = new(router, node.Type, []) { Executor = new ComponentExecutor(node, router.Config) };
}

public sealed class To(Router router, string path, Configuration config)
{
    private readonly List<Process> _processes = [];
    public bool HasVars { get; init; }
    public string Path { get; internal set; } = path;
    public Configuration Configuration => config;
    public IReadOnlyList<Process> Processes => _processes;
    public IExecutor? Executor { get; set; }
    public bool IsWait { get; private set; }
    public RuleContextOption[] Options { get; private set; } = [];
    public Router End() => router;
    public To Process(Process p) { _processes.Add(p); return this; }
    public To Transform(Process p) => Process(p);
    public To Wait(bool wait = true) { IsWait = wait; return this; }
    public To SetOptions(params RuleContextOption[] opts) { Options = opts; return this; }
    public string Resolve(IReadOnlyDictionary<string, string> dict) => HasVars ? Str.SprintfDict(Path, dict) : Path;
    public Task ExecuteAsync(Context ctx, Exchange exchange) => Executor?.ExecuteAsync(ctx, router, exchange) ?? Task.CompletedTask;

    internal void RunProcesses(Exchange exchange)
    {
        foreach (var p in _processes) if (!p(router, exchange)) break;
    }
}

public interface IExecutor
{
    IExecutor New();
    bool SupportsPathVariables { get; }
    void Init(Config config, Configuration configuration);
    Task ExecuteAsync(Context ctx, Router router, Exchange exchange);
}

public sealed class ExecutorFactory
{
    private readonly ConcurrentDictionary<string, IExecutor> _executors = new();
    public static ExecutorFactory Default { get; } = new();
    static ExecutorFactory()
    {
        Default.Register("chain", new ChainExecutor());
        Default.Register("component", new ComponentExecutor(null, new()));
    }
    public void Register(string name, IExecutor executor) => _executors[name] = executor;
    public bool TryNew(string name, out IExecutor executor)
    {
        var ok = _executors.TryGetValue(name, out var e);
        executor = ok ? e!.New() : null!;
        return ok;
    }
}

public sealed class ChainExecutor : IExecutor
{
    public IExecutor New() => new ChainExecutor();
    public bool SupportsPathVariables => true;
    public void Init(Config config, Configuration configuration) { }

    internal static OnEndFunc Callback(To to, Exchange exchange) => (_, msg, err, _) =>
        to.RunProcesses(new Exchange(exchange.In, new ScopedMessage(exchange.Out is IScopedOut s ? s.Scope(msg) : exchange.Out, msg) { Error = err }) { Context = exchange.Context, SyncRoot = exchange.SyncRoot });

    public async Task ExecuteAsync(Context ctx, Router router, Exchange exchange)
    {
        if (router.FromFlow?.ToFlow is not { } to || exchange.In.GetMsg() is not { } msg) return;
        if (msg.Metadata.GetValue(Keys.TriggerSource).Length == 0) msg.Metadata.PutValue(Keys.TriggerSource, Keys.TriggerSourceEndpoint);
        var target = to.Resolve(msg.Metadata.ReadOnlyValues()).Split(':');
        if (router.GetPool(exchange).Get(target[0]) is not { } engine)
        {
            var err = Errors.Wrap($"chainId={target[0]} not found error", Errors.RuleChainNotFound);
            exchange.Out.Error = err;
            router.Config.Logger?.Error($"endpoint route to chain failed: {err.Message}");
            to.RunProcesses(exchange);
            return;
        }
        List<RuleContextOption> opts = [.. to.Options, Options.WithContext(ctx)];
        if (target.Length > 1) opts.Add(Options.StartNode(target[1]));
        opts.Add(Options.OnEnd(Callback(to, exchange)));
        if (msg.Metadata.GetValue(Keys.DebugMode) == Keys.ValueTrue) opts.Add(Options.DebugMode(true));
        if (msg.Metadata.GetValue(Keys.SkipTellNext) == Keys.ValueTrue) opts.Add(Options.SkipTellNext());
        if (to.IsWait) await engine.OnMsgAndWaitAsync(msg, [.. opts]).ConfigureAwait(false);
        else engine.OnMsg(msg, [.. opts]);
    }
}

public sealed class ComponentExecutor(INode? component, Config config) : IExecutor
{
    private INode? _component = component;
    private Config _config = config;
    public IExecutor New() => new ComponentExecutor(null, new());
    public bool SupportsPathVariables => false;

    public void Init(Config config, Configuration configuration)
    {
        _config = config;
        _component = config.ComponentsRegistry!.NewNode(Str.ToString(configuration.GetValueOrDefault("_path")));
        _component.Init(config, configuration);
    }

    public async Task ExecuteAsync(Context ctx, Router router, Exchange exchange)
    {
        if (_component is null || router.FromFlow?.ToFlow is not { } to || exchange.In.GetMsg() is not { } msg) return;
        var rc = new DefaultRuleContext(ctx, _config, null, null, null, _config.Pool, ChainExecutor.Callback(to, exchange), RuleEnginePool.Default);
        // The component is the only node: its Tell* calls end the flow.
        rc.IsFirst = false;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rc.SetOnAllNodeCompleted(() => done.TrySetResult());
        await _component.OnMsgAsync(rc, msg).ConfigureAwait(false);
        if (to.IsWait) await done.Task.ConfigureAwait(false);
    }
}

public abstract class EndpointBase : IEndpoint, ICategory, IDisposable
{
    private readonly Lock _lock = new();
    private Process[] _interceptors = [];
    protected ILogger? Logger { get; set; }
    protected OnEvent? OnEventHandler { get; private set; }
    public ConcurrentDictionary<string, Router> RouterStorage { get; } = new();

    public abstract string Type { get; }
    public abstract string Id { get; }
    public abstract INode New();
    public abstract void Init(Config ruleConfig, Configuration configuration);
    public abstract Task StartAsync();
    public abstract string AddRouter(Router router, params object?[] args);
    public abstract void RemoveRouter(string routerId, params object?[] args);
    public string Category => "endpoint";
    public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => throw new NotSupportedException("not support this method");
    public virtual void SetOnEvent(OnEvent? onEvent) => OnEventHandler = onEvent;
    public virtual void AddInterceptors(params Process[] interceptors) { lock (_lock) _interceptors = [.. _interceptors, .. interceptors]; }

    public virtual void Destroy()
    {
        lock (_lock) _interceptors = [];
        RouterStorage.Clear();
    }

    /// <summary>Same as <see cref="Destroy"/>, so an endpoint can live in a <c>using</c>; calling it again is harmless.</summary>
    public void Dispose()
    {
        Destroy();
        GC.SuppressFinalize(this);
    }

    protected static string EnsureRouterId(Router router) { if (router.Id.Length == 0) router.Id = router.FromPath; return router.Id; }
    protected static RuleChain? GetRuleChainDefinition(Configuration c) => c.GetValueOrDefault(Keys.RuleChainDefinition) as RuleChain;

    /// <summary>Interceptors, From steps, then the target. Cancellation is checked between stages and reported on the response.</summary>
    public async Task DoProcessAsync(Context? baseCtx, Router router, Exchange exchange)
    {
        var ctx = baseCtx ?? Context.Background;
        if (Cancelled(ctx, exchange, "")) return;
        ctx = RouterContext(router, ctx, exchange);
        if (!PassesInterceptors(ctx, router, exchange)) return;
        if (Cancelled(ctx, exchange, " before From")) return;
        if (router.FromFlow is not { } from || !from.ExecuteProcess(exchange)) return;
        if (Cancelled(ctx, exchange, " before To")) return;
        if (from.ToFlow is { } to) await to.ExecuteAsync(ctx, exchange).ConfigureAwait(false);
    }

    /// <summary>The router's ContextFunc may replace the context (also set on the exchange); returning null detaches it.</summary>
    private static Context RouterContext(Router router, Context ctx, Exchange exchange)
    {
        if (router.ContextFunc is not { } f) return ctx;
        if (f(ctx, exchange) is not { } custom) return Context.Background;
        exchange.Context = custom;
        return custom;
    }

    /// <summary>Every interceptor in order; any one returning false, or a cancellation, stops the exchange.</summary>
    private bool PassesInterceptors(Context ctx, Router router, Exchange exchange)
    {
        foreach (var i in _interceptors)
            if (Cancelled(ctx, exchange, " during interceptor") || !i(router, exchange)) return false;
        return true;
    }

    /// <summary>True, with the error set on the response, when the context has been cancelled.</summary>
    private static bool Cancelled(Context ctx, Exchange exchange, string stage)
    {
        if (ctx.Err is not { } err) return false;
        exchange.Out.Error = Errors.Wrap($"processing cancelled{stage}", err);
        return true;
    }
}

/// <summary>Named steps usable from DSL.</summary>
public sealed class Processors
{
    private readonly ConcurrentDictionary<string, Process> _items = new();
    public static Processors In { get; } = new();
    public static Processors Out { get; } = new();

    static Processors()
    {
        static Process SetType(string dataType, string contentType) => (_, e) =>
        {
            e.In.GetMsg()!.DataType = dataType;
            e.Out.SetHeader("Content-Type", contentType);
            return true;
        };
        In.Register("headersToMetadata", (_, e) =>
        {
            var msg = e.In.GetMsg()!;
            foreach (var (k, v) in e.In.Headers()) msg.Metadata.PutValue(k, v);
            return true;
        });
        In.Register("setJsonDataType", SetType(DataTypes.Json, "application/json"));
        In.Register("setTextDataType", SetType(DataTypes.Text, "text/plain"));
        In.Register("setBinaryDataType", SetType(DataTypes.Binary, "application/octet-stream"));
        In.Register("toHex", (_, e) =>
        {
            var from = e.In.From();
            e.In.SetMsg(RuleMsg.New(0, from, DataTypes.Text, new Metadata { ["topic"] = from }, Convert.ToHexString(e.In.Body())));
            return true;
        });
        static bool WriteError(Exchange e)
        {
            if (e.Out.Error is not { } err) return false;
            e.Out.SetStatusCode(400);
            e.Out.SetBody(Encoding.UTF8.GetBytes(err.Message));
            return true;
        }
        Out.Register("responseToBody", (_, e) =>
        {
            lock (e.SyncRoot)
            {
                if (WriteError(e) || e.Out.GetMsg() is not { } msg) return true;
                if (msg.DataType == DataTypes.Json && e.Out.GetHeader("Content-Type").Length == 0) e.Out.SetHeader("Content-Type", "application/json");
                e.Out.SetBody(msg.GetBytes());
                return true;
            }
        });
        Out.Register("metadataToHeaders", (_, e) =>
        {
            lock (e.SyncRoot)
            {
                if (!WriteError(e)) e.Out.GetMsg()?.Metadata.ForEach((k, v) => { e.Out.SetHeader(k, v); return true; });
                return true;
            }
        });
    }

    public void Register(string name, Process p) => _items[name] = p;
    public void RegisterAll(IEnumerable<KeyValuePair<string, Process>> ps) { foreach (var (k, v) in ps) _items[k] = v; }
    public void Unregister(params string[] names) { foreach (var n in names) _items.TryRemove(n, out _); }
    public Process? Get(string name) => _items.GetValueOrDefault(name);
    public IReadOnlyCollection<string> Names => [.. _items.Keys];
}
