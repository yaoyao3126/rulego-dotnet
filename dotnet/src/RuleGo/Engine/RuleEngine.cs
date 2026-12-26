using RuleGo.Aspects;
namespace RuleGo.Engine;

public sealed class RuleEngine : IRuleEngine, IInstanceVars
{
    private sealed record ChainAspects(IStartAspect[] Start, IEndAspect[] End, ICompletedAspect[] Completed);

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private readonly GracefulShutdown _shutdown = new();
    private readonly Lock _reloadLock = new();
    private readonly List<string> _aliases = [];
    private IRuleEnginePool _pool = RuleEnginePool.Default;
    private RuleChainCtx? _root;
    private AspectList _aspects = AspectList.Empty;
    private ChainAspects? _chainAspects;
    private volatile bool _initialized;
    /// <summary>The vars this engine was bound with, never changed in place; null for a plain engine.</summary>
    private volatile Dictionary<string, string>? _instanceVars;
    private long _maxReloadWaiters = 1000, _reloadWaiters;

    /// <summary>Prototypes of aspects every engine gets unless it supplies its own instance of the same type.</summary>
    public static List<IAspect> BuiltinAspects { get; } = [new ValidatorAspect(), new DebugAspect(), new MetricsAspect(), new BusinessLogAspect(), new EndpointAspect()];

    public string Id { get; private set; }
    public Config Config { get; private set; } = NewConfig();
    public IReadOnlyList<string> Aliases => _aliases;
    public Dictionary<string, string>? Vars => _instanceVars is { } vars ? new(vars) : null;
    public void SetInstanceVars(IReadOnlyDictionary<string, string>? vars) => _instanceVars = new(vars ?? new Dictionary<string, string>());
    public Action<string, string, string>? OnUpdated { get; set; }
    public IReadOnlyList<IAspect> Aspects => _aspects.Items;
    public GracefulShutdown Shutdown => _shutdown;

    /// <summary>Config with engine defaults: parser, component registry, script functions, cache.</summary>
    public static Config NewConfig(Action<Config>? configure = null)
    {
        var c = new Config();
        configure?.Invoke(c);
        return WithDefaults(c);
    }

    private static Config WithDefaults(Config c)
    {
        c.Parser ??= new JsonParser();
        c.ComponentsRegistry ??= RuleComponentRegistry.Default;
        foreach (var (name, f) in BuiltinFuncs.Script.GetAll()) c.RegisterUdf(name, f);
        c.Cache ??= MemoryCache.Default;
        return c;
    }

    public RuleEngine(string id, string def, params RuleEngineOption[] opts)
    {
        if (string.IsNullOrEmpty(def)) throw new RuleGoException("def can not nil");
        Id = id;
        ReloadSelf(def, opts);
        var chainId = _root!.Id.Id;
        if (id.Length == 0) { Id = chainId; return; }
        _root.Id = new(id, ComponentType.Chain);
        if (chainId.Length > 0 && chainId != id) _aliases.Add(chainId);
    }

    public void SetConfig(Config config)
    {
        var c = config with { };
        c.Parser ??= new JsonParser();
        c.ComponentsRegistry ??= RuleComponentRegistry.Default;
        Config = c;
    }

    private IAspect[]? _customAspects;
    public void SetAspects(params IAspect[] aspects) => _customAspects = aspects;
    public void SetRuleEnginePool(IRuleEnginePool pool) { _pool = pool; _root?.SetRuleEnginePool(pool); }

    private void InitAspects()
    {
        var list = (_customAspects ?? []).Select(a => a.New()).ToList();
        foreach (var b in BuiltinAspects)
            if (!list.Any(a => a.GetType() == b.GetType())) list.Add(b.New());
        _aspects = new(list);
        _customAspects = null;
    }

    public void Reload(params RuleEngineOption[] opts) => ReloadSelf(Dsl() ?? throw Errors.EngineNotInitialized, opts);

    public void ReloadSelf(string def, params RuleEngineOption[] opts) { lock (_reloadLock) ReloadLocked(def, opts); }

    private void ReloadLocked(string dsl, RuleEngineOption[] opts)
    {
        var previousVars = _instanceVars;
        var running = _root?.Definition;
        foreach (var o in opts) o(this);
        if (IsShuttingDown) throw Errors.EngineShuttingDown;
        try
        {
            StateScopeName.ValidateAll(Config);
            if (_instanceVars is { } vars) dsl = BindInstance(dsl, vars);
            if (Initialized) ReloadRunning(dsl);
            else Load(dsl);
        }
        catch
        {
            // Still on the old definition, so back to the vars it was bound with.
            if (ReferenceEquals(running, _root?.Definition)) _instanceVars = previousVars;
            throw;
        }
        finally { _chainAspects = new(_aspects.Of<IStartAspect>(), _aspects.Of<IEndAspect>(), _aspects.Of<ICompletedAspect>()); }
    }

    /// <summary>The definition as this engine's instance; throws naming the vars that have no value.</summary>
    private string BindInstance(string dsl, Dictionary<string, string> vars)
    {
        var def = Config.Parser!.DecodeRuleChain(dsl);
        var missing = DslUtil.CheckMissingVars(def, DslUtil.BindInstanceDef(def, Id, vars));
        if (missing.Count > 0) throw new RuleGoException($"missing vars: {string.Join(", ", missing)}");
        return Config.Parser.EncodeRuleChain(def);
    }

    /// <summary>A loaded engine reloads in place once running messages finish; new ones wait meanwhile.</summary>
    private void ReloadRunning(string dsl)
    {
        _shutdown.IsReloading = true;
        try
        {
            _shutdown.WaitForActiveOperationsAsync(DefaultTimeout).GetAwaiter().GetResult();
            if (_customAspects is not null) _aspects = new(_customAspects);
            _customAspects = null;
            _root!.SetConfigAndAspects(Config, _aspects);
            _root.ReloadSelf(dsl);
            OnUpdated?.Invoke(Id, Id, dsl);
        }
        finally { _shutdown.IsReloading = false; }
    }

    /// <summary>First load: parse, build the chain under the engine's id (the definition's own, else the engine's), announce it.</summary>
    private void Load(string dsl)
    {
        InitAspects();
        var def = Config.Parser!.DecodeRuleChain(dsl);
        if (def.Info.Disabled) throw Errors.EngineDisabled;
        var ctx = RuleChainCtx.Init(Config, _aspects, def, _pool);
        if (_root is not null) ctx.Id = _root.Id;
        else if (Id.Length > 0 && def.Info.Id.Length == 0) ctx.Id = new(Id, ComponentType.Chain);
        _root = ctx;
        foreach (var a in _aspects.Of<IOnCreatedAspect>()) a.OnCreated(ctx);
        _initialized = true;
    }

    public void ReloadChild(string ruleNodeId, string dsl)
    {
        lock (_reloadLock)
        {
            if (string.IsNullOrEmpty(dsl)) throw Errors.EngineDslEmpty;
            if (_root is null) throw Errors.EngineNotInitialized;
            if (IsShuttingDown) throw Errors.EngineShuttingDown;
            if (ruleNodeId.Length == 0) { ReloadLocked(dsl, []); return; }
            _shutdown.IsReloading = true;
            try
            {
                _shutdown.WaitForActiveOperationsAsync(DefaultTimeout).GetAwaiter().GetResult();
                _root.ReloadChild(new(ruleNodeId), dsl);
                OnUpdated?.Invoke(Id, ruleNodeId, Dsl()!);
            }
            finally { _shutdown.IsReloading = false; }
        }
    }

    public string? Dsl() => _root?.Dsl();
    public RuleChain Definition => _root?.Definition ?? new();
    public bool Initialized => _initialized && _root is not null;
    public bool IsShuttingDown => _shutdown.IsShuttingDown;
    public IChainCtx? RootRuleChainCtx => _root;
    public IRuleContext? RootRuleContext => _root?.Root;
    public EngineMetrics? GetMetrics() => _aspects.Items.OfType<MetricsAspect>().FirstOrDefault()?.Metrics;

    public string? NodeDsl(RuleNodeId chainId, RuleNodeId childNodeId)
    {
        if (_root is null) return null;
        var parent = string.IsNullOrEmpty(chainId.Id) ? _root : _root.GetNodeById(chainId);
        return parent?.GetNodeById(childNodeId)?.Dsl();
    }

    public async Task StopAsync(Context? ctx = null)
    {
        if (!_shutdown.BeginShutdown())
        {
            var limit = Environment.TickCount64 + (long)DefaultTimeout.TotalMilliseconds;
            while (Initialized && Environment.TickCount64 < limit) await Task.Delay(50).ConfigureAwait(false);
            if (Initialized) ForceStop();
            return;
        }
        // A null context asks for an immediate stop; a context without a deadline gets the default grace period.
        var timeout = ctx is null ? TimeSpan.Zero : ctx.Deadline is { } d ? d - DateTimeOffset.UtcNow : DefaultTimeout;
        if (timeout > TimeSpan.Zero && !await _shutdown.WaitForActiveOperationsAsync(timeout).ConfigureAwait(false))
        {
            Config.Logger?.Warn($"Graceful shutdown timeout after {Str.GoDuration(timeout)}, forcing context cancellation");
            _shutdown.ForceStop();
            await _shutdown.WaitForActiveOperationsAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        ForceStop();
    }

    private void ForceStop()
    {
        _shutdown.ForceStop();
        if (_root is { } root)
        {
            root.Destroy();
            try { Config.Cache?.DeleteByPrefix(root.Id.Id + Keys.NamespaceSeparator); }
            catch (Exception e) { Config.Logger?.Error($"Cache cleanup failed: {e.Message}"); }
        }
        _initialized = false;
    }

    public void OnMsg(RuleMsg msg, params RuleContextOption[] opts) => _ = Process(msg, false, opts);
    public Task OnMsgAndWaitAsync(RuleMsg msg, params RuleContextOption[] opts) => Process(msg, true, opts);

    private async Task Process(RuleMsg msg, bool wait, RuleContextOption[] opts)
    {
        if (_root is null) { RejectUninitialized(msg, opts); return; }
        if (!await AdmitAsync(msg, opts).ConfigureAwait(false)) return;
        _shutdown.Increment();
        var ctx = CreateRootContext(msg, opts);
        if (Start(ctx, msg) is not { } started) return;
        msg = started;
        var done = wait ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        ctx.SyncWait = wait;
        WrapEnd(ctx);
        WrapCompleted(ctx, msg, done);
        var dispatch = ctx.RestoreNodes is not null ? Restore(ctx, msg) : ctx.TellOrElse(msg, null, "", ctx.RelationTypeList);
        if (done is null) return;
        await done.Task.ConfigureAwait(false);
        _ = dispatch;
    }

    /// <summary>The message after start-advice, or null when the run was rejected (shutdown, empty chain, invalid context, advice failure).</summary>
    private RuleMsg? Start(DefaultRuleContext ctx, RuleMsg msg)
    {
        if (IsShuttingDown) return RejectCounted(msg, ctx, Errors.EngineShuttingDown);
        ApplyShutdownContext(ctx);
        if ((_root!.IsEmpty ? Errors.RuleChainHasNoNodes : ctx.Err) is { } invalid) return RejectCounted(msg, ctx, invalid);
        try { return OnStart(ctx, msg); }
        catch (Exception e) { return RejectCounted(msg, ctx, e); }
    }

    private RuleMsg? RejectCounted(RuleMsg msg, DefaultRuleContext ctx, Exception reason)
    {
        Reject(msg, ctx, reason, true);
        return null;
    }

    /// <summary>No chain loaded: the caller's end callback hears it, through a context that runs nothing.</summary>
    private void RejectUninitialized(RuleMsg msg, RuleContextOption[] opts)
    {
        var temp = new DefaultRuleContext(Context.Background, Config, null, null, null, null, null, null);
        foreach (var o in opts) o(temp);
        temp.EndFunc?.Invoke(null, msg, Errors.EngineNotInitialized, RelationTypes.Failure);
    }

    /// <summary>
    /// Whether the message may run: not while shutting down; during a reload it waits (up to 30s, and only as one of
    /// the bounded waiters) for the reload to finish. A refused message has been rejected to its caller.
    /// </summary>
    private async Task<bool> AdmitAsync(RuleMsg msg, RuleContextOption[] opts)
    {
        if (IsShuttingDown) return Refuse(msg, opts, Errors.EngineShuttingDown);
        if (!_shutdown.IsReloading) return true;
        if (!TryAddReloadWaiter())
        {
            Config.Logger?.Warn("RuleEngine: " + Errors.EngineReloadBackpressureLimit.Message);
            return Refuse(msg, opts, Errors.EngineReloadBackpressureLimit);
        }
        try
        {
            return await _shutdown.WaitForReloadCompleteAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false) || Refuse(msg, opts, Errors.EngineReloadTimeout);
        }
        finally { if (_maxReloadWaiters > 0) Interlocked.Decrement(ref _reloadWaiters); }
    }

    private bool Refuse(RuleMsg msg, RuleContextOption[] opts, Exception reason)
    {
        Reject(msg, CreateRootContext(msg, opts), reason, false);
        return false;
    }

    /// <summary>End-advice runs on every branch's end before the caller's end callback.</summary>
    private void WrapEnd(DefaultRuleContext ctx)
    {
        var userEnd = ctx.EndFunc;
        ctx.EndFunc = (c, m, err, rel) =>
        {
            foreach (var a in _chainAspects!.End) if (a.PointCut(ctx, m, rel)) m = a.End(ctx, m, err, rel);
            userEnd?.Invoke(c, m, err, rel);
        };
    }

    /// <summary>When every node is done: completed-advice, the caller's callback, the run snapshot; then the run leaves the shutdown count.</summary>
    private void WrapCompleted(DefaultRuleContext ctx, RuleMsg started, TaskCompletionSource? done)
    {
        var userCompleted = ctx.AllNodeCompleted;
        ctx.AllNodeCompleted = () =>
        {
            try
            {
                var m = started;
                foreach (var a in _chainAspects!.Completed) if (a.PointCut(ctx, m, "")) m = a.Completed(ctx, m);
                userCompleted?.Invoke();
                ctx.Snapshot!.OnRuleChainCompleted(ctx);
            }
            catch (Exception e) { Config.Logger?.Error($"OnAllNodeCompleted callback failed: {e}"); }
            finally
            {
                _shutdown.Decrement();
                done?.TrySetResult();
            }
        };
    }

    private Task Restore(DefaultRuleContext root, RuleMsg msg)
    {
        var requests = root.RestoreNodes!;
        var lca = root.Chain!.GetLcaOfNodes([.. requests.Select(r => new RuleNodeId(r.NodeId))]);
        if (root.Chain.GetNodeById(lca ?? new("")) is not { } parentNode)
        {
            Reject(msg, root, Errors.Wrap($"restore parent node id={lca?.Id} not found", Errors.NodeNotFound), false);
            return Task.CompletedTask;
        }
        var parent = root.Next(parentNode);
        parent.SetPendingChildren(requests.Length);
        root.ChildReady(msg, RelationTypes.Success);
        var tasks = new List<Task>();
        foreach (var req in requests)
        {
            if (root.Chain.GetNodeById(new(req.NodeId)) is not { } node)
            {
                Config.Logger?.Error($"Restore node id={req.NodeId} not found");
                parent.ChildDone();
                continue;
            }
            var child = parent.Next(node);
            child.IsFirst = req.RelationTypes is null or { Length: 0 };
            child.RelationTypeList = req.RelationTypes;
            tasks.Add(child.TellOrElse((req.Msg ?? msg).Copy(), null, "", req.RelationTypes is { Length: 0 } ? null : req.RelationTypes));
        }
        return Task.WhenAll(tasks);
    }

    private void Reject(RuleMsg msg, DefaultRuleContext ctx, Exception err, bool decrement)
    {
        try
        {
            ctx.Config.OnEnd?.Invoke(ctx, msg, err, RelationTypes.Failure);
            ctx.EndFunc?.Invoke(ctx, msg, err, RelationTypes.Failure);
            ctx.AllNodeCompleted?.Invoke();
        }
        catch (Exception e) { Config.Logger?.Error($"OnEnd callback failed: {e}"); }
        finally { if (decrement) _shutdown.Decrement(); }
    }

    private DefaultRuleContext CreateRootContext(RuleMsg msg, RuleContextOption[] opts)
    {
        var r = _root!.Root;
        var ctx = new DefaultRuleContext(r.Context, r.Config, _root, r.From, r.Self, r.Config.Pool, r.EndFunc, _pool)
        {
            IsFirst = r.IsFirst,
            Snapshot = new(msg.Id, _root, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        };
        ctx.OutputCache.SetCacheableNodes(_root.GetReferencedNodes());
        if (_root.IsDebugMode) ctx.SetDebugMode(true);
        foreach (var o in opts) o(ctx);
        var listening = ctx.Config.OnRuleChainCompleted is not null || ctx.Snapshot.OnRuleChainCompletedFunc is not null || ctx.Snapshot.OnNodeCompletedFunc is not null;
        var mode = _root.Definition.Info.GetAdditionalInfo(Keys.AdditionalInfoRunLogMode) as string;
        ctx.Snapshot.CollectDetail = listening && (string.IsNullOrEmpty(mode) ? ctx.Config.RunLogMode : mode) == RunLogModes.Detail;
        return ctx;
    }

    private void ApplyShutdownContext(DefaultRuleContext ctx)
    {
        if (ReferenceEquals(ctx.Context, _root!.Root.Context)) { ctx.Context = _shutdown.ShutdownContext; return; }
        if (ctx.Context.IsDone) return;
        var combined = ctx.Context.Combine(_shutdown.ShutdownContext);
        ctx.Context = combined.Context;
        var original = ctx.AllNodeCompleted;
        ctx.AllNodeCompleted = () => { combined.Cancel(); original?.Invoke(); };
    }

    private RuleMsg OnStart(DefaultRuleContext ctx, RuleMsg msg)
    {
        foreach (var a in _chainAspects!.Start) if (a.PointCut(ctx, msg, "")) msg = a.Start(ctx, msg);
        return msg;
    }

    public void SetMaxReloadWaiters(long maxWaiters) { if (maxWaiters >= 0) Interlocked.Exchange(ref _maxReloadWaiters, maxWaiters); }
    public (long Max, long Current, bool IsReloading) GetReloadWaitersStats() =>
        (Interlocked.Read(ref _maxReloadWaiters), Interlocked.Read(ref _reloadWaiters), _shutdown.IsReloading);

    private bool TryAddReloadWaiter()
    {
        var max = Interlocked.Read(ref _maxReloadWaiters);
        if (max == 0) return true;
        if (Interlocked.Increment(ref _reloadWaiters) <= max) return true;
        Interlocked.Decrement(ref _reloadWaiters);
        return false;
    }
}
