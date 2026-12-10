namespace RuleGo.Engine;

internal enum JoinArrival { First, Waiting, Dropped }

/// <summary>Tracks executed nodes and pending joins for one message execution.</summary>
internal sealed class ContextObserver
{
    private sealed record JoinState(string LcaNodeId, HashSet<string> Expected, Dictionary<string, List<string>> Ancestors, Action<List<WrapperMsg>> Callback);

    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, bool> _executed = new();
    private readonly Dictionary<string, List<WrapperMsg>> _arrivals = [];
    private readonly Dictionary<string, JoinState> _pending = [];
    private readonly HashSet<string> _fired = [];
    private volatile bool _hasJoins;

    public JoinArrival AddInMsg(string joinId, string fromId, string lcaId, HashSet<string> expected, Dictionary<string, List<string>> ancestors,
        RuleMsg msg, string err, Action<List<WrapperMsg>> callback)
    {
        lock (_lock)
        {
            var registered = _pending.TryGetValue(joinId, out var state);
            if (!registered && _arrivals.ContainsKey(joinId)) return JoinArrival.Dropped;
            (_arrivals.TryGetValue(joinId, out var list) ? list : _arrivals[joinId] = []).Add(new(msg, err, fromId));
            if (state is null)
            {
                _pending[joinId] = state = new(lcaId, expected, ancestors, callback);
                _hasJoins = true;
            }
            if (Ready(joinId, state)) Fire(joinId, state);
            return registered ? JoinArrival.Waiting : JoinArrival.First;
        }
    }

    private bool Ready(string joinId, JoinState s)
    {
        var delivered = _arrivals.TryGetValue(joinId, out var l) ? l.Select(w => w.NodeId).ToHashSet() : [];
        if (s.Expected.Count > 0 && s.Expected.IsSubsetOf(delivered)) return true;
        if (s.LcaNodeId.Length == 0 || !_executed.ContainsKey(s.LcaNodeId)) return false;
        // The common ancestor has drained. A missing parent only blocks while an upstream join may still deliver to it.
        return !s.Expected.Any(id => !delivered.Contains(id) && s.Ancestors.TryGetValue(id, out var joins) && joins.Any(JoinLive));
    }

    private bool JoinLive(string joinId) => !_executed.ContainsKey(joinId) && (_fired.Contains(joinId) || _pending.ContainsKey(joinId));

    public void ExecutedNode(string nodeId)
    {
        _executed.TryAdd(nodeId, true);
        if (!_hasJoins) return;
        lock (_lock)
            foreach (var (id, state) in _pending.ToArray())
                if (_pending.ContainsKey(id) && Ready(id, state)) Fire(id, state);
    }

    private void Fire(string joinId, JoinState s)
    {
        _pending.Remove(joinId);
        _fired.Add(joinId);
        s.Callback([.. _arrivals.GetValueOrDefault(joinId) ?? []]);
    }
}

/// <summary>Collects node logs for one message execution when something is listening for them.</summary>
internal sealed class RunSnapshot(string msgId, RuleChainCtx chainCtx, long startTs)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, RuleNodeRunLog> _logs = [];

    public Action<IRuleContext, RuleChainRunSnapshot>? OnRuleChainCompletedFunc;
    public Action<IRuleContext, RuleNodeRunLog>? OnNodeCompletedFunc;
    public OnDebugFunc? OnDebugCustomFunc;
    public bool CollectDetail;

    public bool NeedCollect => CollectDetail || OnRuleChainCompletedFunc is not null || OnNodeCompletedFunc is not null;

    public void Collect(IRuleContext ctx, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err)
    {
        if (!NeedCollect) return;
        RuleNodeRunLog? completed = null;
        lock (_lock)
        {
            if (!_logs.TryGetValue(nodeId, out var log)) _logs[nodeId] = log = new() { Id = nodeId };
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            switch (flowType)
            {
                case FlowTypes.In: (log.InMsg, log.StartTs) = (msg, now); break;
                case FlowTypes.Out: completed = RecordOut(log, msg, relationType, err, now); break;
                case FlowTypes.Log: (log.LogItems ??= []).Add(msg.GetData()); break;
            }
        }
        if (completed is not null) OnNodeCompletedFunc!(ctx, completed);
    }

    /// <summary>The node's output into its log; a copy for the node-completed callback when one is set.</summary>
    private RuleNodeRunLog? RecordOut(RuleNodeRunLog log, RuleMsg msg, string relationType, Exception? err, long now)
    {
        (log.OutMsg, log.RelationType, log.EndTs) = (msg, relationType, now);
        if (err is not null) log.Err = err.Message;
        return OnNodeCompletedFunc is null ? null : log.Clone();
    }

    private RuleChainRunSnapshot Create()
    {
        List<RuleNodeRunLog> logs;
        lock (_lock) logs = [.. _logs.Values.Select(l => l.Clone())];
        var def = chainCtx.Definition;
        return new()
        {
            Info = def.Info, Metadata = def.Metadata, Id = msgId, StartTs = startTs, EndTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Logs = [.. logs.OrderBy(l => l.StartTs == 0).ThenBy(l => l.StartTs).ThenBy(l => l.InMsg.Ts).ThenBy(l => l.Id, StringComparer.Ordinal)],
        };
    }

    public void OnRuleChainCompleted(DefaultRuleContext ctx) => (OnRuleChainCompletedFunc ?? ctx.Config.OnRuleChainCompleted)?.Invoke(ctx, Create());
}

public sealed class DefaultRuleContext : IRuleContext
{
    private readonly RuleChainCtx? _chain;
    private readonly ITaskPool? _pool;
    private readonly NodeAspects _aspects;
    private readonly ContextObserver _observer;
    private RuleMsg? _out;
    private int _waiting, _joinArrivalSettled, _settlePending, _completedDone, _debugOverride;
    private bool _skipTellNext;

    internal DefaultRuleContext? Parent;
    internal bool IsFirst, SyncWait;
    internal string[]? RelationTypeList;
    internal Action? AllNodeCompleted;
    internal RunSnapshot? Snapshot;
    internal NodeOutputCache OutputCache;
    internal NodeRequest[]? RestoreNodes;
    internal Exception? Err;
    internal IRuleEnginePool? EnginePool;

    public Context Context { get; set; }
    public Config Config { get; }
    public INodeCtx? From { get; }
    public INodeCtx? Self { get; internal set; }
    public INodeCtx? RuleChain => _chain;
    public OnEndFunc? EndFunc { get; set; }
    public ICache? GlobalCache => Config.Cache;
    public ICache? ChainCache { get; }
    public bool HasEndNode { get; private set; }

    public DefaultRuleContext(Context context, Config config, RuleChainCtx? chain, INodeCtx? from, INodeCtx? self, ITaskPool? pool, OnEndFunc? onEnd, IRuleEnginePool? enginePool)
    {
        (Context, Config, _chain, From, Self, _pool, EndFunc, EnginePool) = (context, config, chain, from, self, pool, onEnd, enginePool);
        IsFirst = from is null;
        _aspects = chain is { Aspects.Count: > 0 } ? chain.NodeAspects : NodeAspects.Split(new AspectList(RuleEngine.BuiltinAspects.Select(a => a.New())));
        _observer = new();
        OutputCache = new();
        if (chain is not null)
        {
            if (chain.Id.Id.Length > 0) ChainCache = new NamespaceCache(config.Cache, chain.Id.Id + Keys.NamespaceSeparator);
            HasEndNode = chain.HasEndNode;
        }
    }

    /// <summary>Context for the next node; shares per-message state with its parent.</summary>
    private DefaultRuleContext(DefaultRuleContext parent, INodeCtx next)
    {
        Parent = parent;
        (Config, _chain, _pool, EndFunc, EnginePool, Context) = (parent.Config, parent._chain, parent._pool, parent.EndFunc, parent.EnginePool, parent.Context);
        (From, Self) = (parent.Self, next);
        (_skipTellNext, SyncWait, _aspects, Snapshot, _observer) = (parent._skipTellNext, parent.SyncWait, parent._aspects, parent.Snapshot, parent._observer);
        (Err, ChainCache, OutputCache, HasEndNode) = (parent.Err, parent.ChainCache, parent.OutputCache, parent.HasEndNode);
        _debugOverride = Volatile.Read(ref parent._debugOverride);
    }

    /// <summary>Marks a standalone context: the component's Tell* calls end the flow instead of dispatching to itself.</summary>
    public void AsTerminal() => IsFirst = false;

    internal DefaultRuleContext Next(INodeCtx node) => new(this, node);
    internal RuleChainCtx? Chain => _chain;
    internal void SetWaiting(int n) => Volatile.Write(ref _waiting, n);

    public Task TellSuccess(RuleMsg msg) => TellOrElse(msg, null, "", [RelationTypes.Success]);
    public Task TellFailure(RuleMsg msg, Exception? err) => TellOrElse(msg, err, "", [RelationTypes.Failure]);
    public Task TellNext(RuleMsg msg, params string[] relationTypes) => TellOrElse(msg, null, "", relationTypes);
    public Task TellNextOrElse(RuleMsg msg, string defaultRelationType, params string[] relationTypes) => TellOrElse(msg, null, defaultRelationType, relationTypes);

    public void TellSelf(RuleMsg msg, long delayMs) => _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromMilliseconds(delayMs)).ConfigureAwait(false);
        try { if (Self is not null) await Self.OnMsgAsync(this, msg).ConfigureAwait(false); }
        catch (Exception e) { await FailNode(Self!, this, msg, e, "").ConfigureAwait(false); }
    });

    public bool TellCollect(RuleMsg msg, Action<List<WrapperMsg>> callback)
    {
        var selfId = GetSelfId();
        var fromId = From?.GetNodeId().Id ?? "";
        var lca = "";
        HashSet<string> expected = [];
        Dictionary<string, List<string>> ancestors = [];
        if (_chain is not null && Self is not null)
        {
            var id = Self.GetNodeId();
            lca = _chain.GetLca(id)?.Id ?? "";
            if (_chain.GetParentNodeIds(id) is { Count: > 0 } parents)
            {
                expected = [.. parents.Select(p => p.Id)];
                ancestors = _chain.JoinAncestors(selfId, expected);
            }
        }
        var state = _observer.AddInMsg(selfId, fromId, lca, expected, ancestors, msg, Err?.Message ?? "", callback);
        if (state == JoinArrival.Dropped) Config.Logger?.Warn($"join node {selfId} already completed, message from {fromId} dropped");
        if (Parent is not null)
        {
            Parent.ChildDoneWithoutCallback();
            Volatile.Write(ref _joinArrivalSettled, 1);
        }
        return state == JoinArrival.First;
    }

    public RuleMsg NewMsg(string msgType, Metadata? metadata, string data) => RuleMsg.New(0, msgType, DataTypes.Json, metadata, data);
    public string GetSelfId() => Self?.GetNodeId().Id ?? "";
    public void SetOnAllNodeCompleted(Action? onAllNodeCompleted) => AllNodeCompleted = onAllNodeCompleted;
    public RuleMsg? GetOut() => _out;
    public Exception? GetErr() => Err;
    public string[]? GetRelationTypes() => RelationTypeList;
    public RuleMsg? GetNodeRuleMsg(string nodeId) => OutputCache.GetNodeRuleMsg(nodeId);

    public void SubmitTask(Func<Task> task)
    {
        async Task Safe()
        {
            try { await task().ConfigureAwait(false); }
            catch (Exception e) { Config.Logger?.Error($"SubmitTask failed: {e}"); }
        }
        if (_pool is null) { _ = Task.Run(Safe); return; }
        try { _pool.Submit(Safe); }
        catch (RuleGoException e)
        {
            Config.Logger?.Warn($"SubmitTask error:{e.Message}, fallback to caller");
            _ = Safe();
        }
    }

    internal IRuleEnginePool GetRuleChainPool() => EnginePool ?? RuleEnginePool.Default;

    public Task TellFlow(string ruleChainId, RuleMsg msg, params RuleContextOption[] opts)
    {
        if (GetRuleChainPool().Get(ruleChainId) is not { } e)
            return TellFailure(msg, Errors.Wrap($"ruleChain id={ruleChainId} not found", Errors.RuleChainNotFound));
        e.OnMsg(WithCrossChainSource(msg), IsDebugMode ? [Options.DebugMode(true), .. opts] : opts);
        return Task.CompletedTask;
    }

    private RuleMsg WithCrossChainSource(RuleMsg msg)
    {
        msg = msg.Copy();
        if (_chain is not null) msg.Metadata.PutValue(Keys.FromChainId, _chain.Id.Id);
        if (GetSelfId() is { Length: > 0 } id) msg.Metadata.PutValue(Keys.FromNodeId, id);
        return msg;
    }

    public Task TellNode(Context ctx, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted) =>
        TellNode(ctx, nodeId, msg, skipTellNext, onEnd, onAllNodeCompleted, IsDebugMode);

    private Task TellNode(Context ctx, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted, bool debug)
    {
        var id = new RuleNodeId(nodeId);
        if (_chain?.GetNodeById(id) is not { } node)
        {
            onEnd?.Invoke(this, msg, Errors.Wrap($"node id={nodeId} not found", Errors.NodeNotFound), RelationTypes.Failure);
            onAllNodeCompleted?.Invoke();
            return Task.CompletedTask;
        }
        var root = new DefaultRuleContext(ctx, Config, _chain, null, node, _pool, onEnd, EnginePool)
        {
            AllNodeCompleted = onAllNodeCompleted, _skipTellNext = skipTellNext, OutputCache = OutputCache,
            HasEndNode = !skipTellNext && _chain.HasEndDescendant(id),
        };
        if (debug) root.SetDebugMode(true);
        return root.TellOrElse(msg, null, "", [""]);
    }

    public Task TellChainNode(Context ctx, string ruleChainId, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted)
    {
        if (ruleChainId.Length == 0 || _chain?.Id.Id == ruleChainId) return TellNode(ctx, nodeId, msg, skipTellNext, onEnd, onAllNodeCompleted);
        Task Fail(Exception err)
        {
            onEnd?.Invoke(this, msg, err, RelationTypes.Failure);
            onAllNodeCompleted?.Invoke();
            return Task.CompletedTask;
        }
        if (GetRuleChainPool().Get(ruleChainId) is not { } e) return Fail(Errors.Wrap($"ruleChain id={ruleChainId} not found", Errors.RuleChainNotFound));
        return e.RootRuleContext switch
        {
            null => Fail(new RuleGoException($"ruleChain id={ruleChainId} root rule context is nil")),
            DefaultRuleContext t => t.TellNode(ctx, nodeId, WithCrossChainSource(msg), skipTellNext, onEnd, onAllNodeCompleted, IsDebugMode),
            var t => t.TellNode(ctx, nodeId, WithCrossChainSource(msg), skipTellNext, onEnd, onAllNodeCompleted),
        };
    }

    private RuleGoException? WrapEndErr(Exception? err) => err is null ? null : Errors.Wrap($"chain={_chain?.Id.Id} node={GetSelfId()}", err);

    public Task DoOnEnd(RuleMsg msg, Exception? err, string relationType)
    {
        var (configEnd, ctxEnd) = (Config.OnEnd, EndFunc);
        var isEnd = Self?.Type == Keys.NodeTypeEnd;
        if (configEnd is not null || ctxEnd is not null)
        {
            var copy = msg.Copy();
            void Fire()
            {
                if (_chain is not null && HasEndNode && !isEnd && !(Config.OnEndWithFailure && relationType == RelationTypes.Failure)) return;
                try { configEnd?.Invoke(this, copy, err, relationType); }
                catch (Exception e) { Config.Logger?.Error($"OnEnd callback failed: {e}"); }
                try { ctxEnd?.Invoke(this, copy, err, relationType); }
                catch (Exception e) { Config.Logger?.Error($"OnEnd callback failed: {e}"); }
            }
            if (relationType == RelationTypes.Stream)
            {
                Fire();
                if (msg.Metadata.Has(Keys.StreamStart)) ChildDone();
            }
            else SubmitTask(() => { Fire(); ChildDone(); return Task.CompletedTask; });
        }
        else ChildDone();
        if (isEnd) ExecuteAfterAop(msg, err, relationType);
        return Task.CompletedTask;
    }

    public void SetCallbackFunc(string functionName, object? f)
    {
        if (Snapshot is null) return;
        switch (functionName, f)
        {
            case (Keys.CallbackOnRuleChainCompleted, Action<IRuleContext, RuleChainRunSnapshot> a): Snapshot.OnRuleChainCompletedFunc = a; break;
            case (Keys.CallbackOnNodeCompleted, Action<IRuleContext, RuleNodeRunLog> a): Snapshot.OnNodeCompletedFunc = a; break;
            case (Keys.CallbackDebug, OnDebugFunc a): Snapshot.OnDebugCustomFunc = a; break;
        }
    }

    public object? GetCallbackFunc(string functionName) => functionName switch
    {
        Keys.CallbackOnRuleChainCompleted => Snapshot?.OnRuleChainCompletedFunc,
        Keys.CallbackOnNodeCompleted => Snapshot?.OnNodeCompletedFunc,
        Keys.CallbackDebug => Snapshot?.OnDebugCustomFunc,
        _ => null,
    };

    public void OnDebug(string ruleChainId, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err)
    {
        var enabled = flowType == FlowTypes.Log || IsDebugMode;
        var (global, custom) = enabled ? (Config.OnDebug, Snapshot?.OnDebugCustomFunc) : (null, null);
        var collect = Snapshot is { NeedCollect: true };
        if (global is null && custom is null && !collect) return;
        var copy = msg.Copy();
        if (global is not null || custom is not null)
            SubmitTask(() =>
            {
                global?.Invoke(ruleChainId, flowType, nodeId, copy, relationType, err);
                custom?.Invoke(ruleChainId, flowType, nodeId, copy, relationType, err);
                return Task.CompletedTask;
            });
        if (collect) Snapshot!.Collect(this, flowType, nodeId, copy, relationType, err);
    }

    public void SetExecuteNodes(params NodeRequest[] nodes)
    {
        if (nodes is [{ RelationTypes: null } single])
        {
            IsFirst = true;
            RelationTypeList = null;
            if (_chain?.GetNodeById(new(single.NodeId)) is { } node) Self = node;
            else Err = Errors.Wrap($"SetExecuteNodes node id={single.NodeId} not found", Errors.NodeNotFound);
            RestoreNodes = null;
            return;
        }
        RestoreNodes = nodes;
    }

    public bool IsDebugMode => Volatile.Read(ref _debugOverride) switch { 1 => true, -1 => false, _ => Self?.IsDebugMode ?? false };
    public void SetDebugMode(bool debugMode) => Volatile.Write(ref _debugOverride, debugMode ? 1 : -1);

    public void SetSkipTellNext(bool skip)
    {
        _skipTellNext = skip;
        if (skip) HasEndNode = false;
    }

    // ---- Completion tracking -------------------------------------------------------------------------------
    // Each context counts the children it dispatched. When the count reaches zero its subtree is complete, which
    // notifies the observer (so joins can fire) and then the parent. A join arrival settles its parent's count
    // early, so later completions must replay to ancestors without decrementing them twice.

    internal void ChildReady(RuleMsg msg, string relationType)
    {
        if (relationType != RelationTypes.Stream || msg.Metadata.Has(Keys.StreamStart)) Interlocked.Increment(ref _waiting);
    }

    internal void ChildDone()
    {
        if (Interlocked.Decrement(ref _waiting) <= 0 && Interlocked.CompareExchange(ref _completedDone, 1, 0) == 0) OnSubtreeCompleted(true);
    }

    private void MarkExecuted()
    {
        var id = GetSelfId();
        if (Parent is null || id != Parent.GetSelfId()) _observer.ExecutedNode(id);
    }

    private void OnSubtreeCompleted(bool propagate)
    {
        if (propagate && Parent is not null)
        {
            if (Volatile.Read(ref _joinArrivalSettled) == 1) Parent.NotifySettledAncestors();
            else Parent.ChildDone();
        }
        MarkExecuted();
        AllNodeCompleted?.Invoke();
    }

    private bool StillWaiting()
    {
        if (Volatile.Read(ref _waiting) <= 0) return false;
        Interlocked.Exchange(ref _settlePending, 1);
        return Volatile.Read(ref _waiting) > 0;
    }

    private void NotifySettledAncestors()
    {
        for (var p = this; p is not null; p = p.Parent)
        {
            if (p.StillWaiting()) return;
            if (Interlocked.CompareExchange(ref p._completedDone, 1, 0) == 0) p.OnSubtreeCompleted(false);
        }
    }

    private void ChildDoneWithoutCallback()
    {
        if (Interlocked.Decrement(ref _waiting) > 0) return;
        if (Parent is not null)
        {
            if (Volatile.Read(ref _joinArrivalSettled) == 1) Parent.ReplaySettledAncestors();
            else Parent.ChildDoneWithoutCallback();
        }
        MarkExecuted();
        if (Volatile.Read(ref _settlePending) == 1) NotifySettledAncestors();
    }

    private void ReplaySettledAncestors()
    {
        for (var p = this; p is not null; p = p.Parent)
        {
            if (p.StillWaiting()) return;
            p.MarkExecuted();
        }
    }

    // ---- Dispatch ------------------------------------------------------------------------------------------

    private INodeCtx[] NextNodes(string relationType) => _chain is null || Self is null ? [] : _chain.GetNextNodes(Self.GetNodeId(), relationType);

    internal Task TellOrElse(RuleMsg msg, Exception? err, string defaultRelationType, string[]? relationTypes)
    {
        if (err is not null) msg.Metadata.PutValue(Keys.ErrorMsg, err.Message);
        _out = msg;
        Err = err;
        if (IsFirst) return TellSelfNode(msg, err, relationTypes is [var first, ..] ? first : "");
        if (relationTypes is null or []) return DoOnEnd(msg, WrapEndErr(err), "");
        var routes = Routes(msg, err, defaultRelationType, relationTypes);
        // Count every child before dispatching any, so a fast child cannot complete this context early.
        foreach (var route in routes)
            for (var i = 0; i < Math.Max(1, route.Nodes.Length); i++) ChildReady(route.Msg, route.Relation);
        return Dispatch(routes, err);
    }

    /// <summary>One relation's targets and the message after-advice produced for it.</summary>
    private readonly record struct Route(string Relation, INodeCtx[] Nodes, RuleMsg Msg);

    /// <summary>Each relation in order through after-advice; with no target for it, the default relation's targets.</summary>
    private Route[] Routes(RuleMsg msg, Exception? err, string defaultRelationType, string[] relationTypes)
    {
        var routes = new Route[relationTypes.Length];
        for (var i = 0; i < routes.Length; i++)
        {
            msg = ExecuteAfterAop(msg, err, relationTypes[i]);
            routes[i] = new(relationTypes[i], Targets(relationTypes[i], defaultRelationType), msg);
        }
        return routes;
    }

    private INodeCtx[] Targets(string relation, string defaultRelationType)
    {
        if (_skipTellNext) return [];
        var nodes = NextNodes(relation);
        return nodes.Length == 0 && defaultRelationType.Length > 0 ? NextNodes(defaultRelationType) : nodes;
    }

    /// <summary>A copy to every target; a relation without targets ends here. Returns the deliveries run inline.</summary>
    private Task Dispatch(Route[] routes, Exception? err)
    {
        var inlineTasks = new List<Task>();
        foreach (var (relation, nodes, msg) in routes)
        {
            if (nodes.Length == 0) { DoOnEnd(msg, WrapEndErr(err), relation); continue; }
            foreach (var node in nodes)
            {
                var copy = msg.Copy();
                if (RunsInline(relation, nodes.Length, routes.Length)) inlineTasks.Add(Deliver(copy, node, relation));
                else SubmitTask(() => Deliver(copy, node, relation));
            }
        }
        return inlineTasks.Count switch { 0 => Task.CompletedTask, 1 => inlineTasks[0], _ => Task.WhenAll(inlineTasks) };
    }

    /// <summary>Stream relations always, and a synchronous call's single target of a single relation, run on this thread.</summary>
    private bool RunsInline(string relation, int targets, int relations) => relation == RelationTypes.Stream || (SyncWait && targets == 1 && relations == 1);

    private Task TellSelfNode(RuleMsg msg, Exception? err, string relationType)
    {
        if (Self is not { } self)
        {
            err ??= Err;
            return DoOnEnd(msg, err, err is not null && relationType.Length == 0 ? RelationTypes.Failure : relationType);
        }
        var copy = msg.Copy();
        if (relationType == RelationTypes.Stream || SyncWait) return Deliver(copy, self, relationType);
        SubmitTask(() => Deliver(copy, self, relationType));
        return Task.CompletedTask;
    }

    private async Task Deliver(RuleMsg msg, INodeCtx node, string relationType)
    {
        try
        {
            if (Context.Err is { } cancelled) { await DoOnEnd(msg, Errors.Wrap("processing cancelled", cancelled), RelationTypes.Failure).ConfigureAwait(false); return; }
            if (Config.MsgMaxHops is > 0 and var limit && msg.BumpHops(limit) is { Exceeded: true } hop)
            {
                var err = new RuleGoException($"{Errors.MsgHopBudgetExceeded.Message}: message {msg.Id} exceeded max hops {limit} (chain={_chain?.Id.Id}, node={node.GetNodeId().Id})", Errors.MsgHopBudgetExceeded);
                if (hop.First) Config.Logger?.Error($"{err.Message}, terminate it to prevent infinite loop");
                await DoOnEnd(msg, err, RelationTypes.Failure).ConfigureAwait(false);
                return;
            }
            OutputCache.StoreNodeOutput(GetSelfId(), msg);
            var next = Next(node);
            if (!await next.ExecuteAroundAop(msg, relationType).ConfigureAwait(false)) { ChildDone(); return; }
            next.RelationTypeList = [relationType];
            // Deep synchronous chains would otherwise grow the stack without bound.
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) await Task.Yield();
            await node.OnMsgAsync(next, msg).ConfigureAwait(false);
        }
        catch (Exception e) { await FailNode(node, this, msg, e, relationType).ConfigureAwait(false); }
    }

    private static Task FailNode(INodeCtx node, DefaultRuleContext ctx, RuleMsg msg, Exception e, string relationType)
    {
        var err = new RuleGoException($"node {node.GetNodeId().Id} panic: {e.Message}", e);
        ctx.Config.Logger?.Error($"{err.Message}\n{e.StackTrace}");
        return ctx.DoOnEnd(ctx.ExecuteAfterAop(msg, err, relationType), err, RelationTypes.Failure);
    }

    private async ValueTask<bool> ExecuteAroundAop(RuleMsg msg, string relationType)
    {
        foreach (var a in _aspects.Before) if (a.PointCut(this, msg, relationType)) msg = a.Before(this, msg, relationType);
        var proceed = true;
        foreach (var a in _aspects.Around)
            if (a.PointCut(this, msg, relationType))
            {
                (msg, var ok) = await a.AroundAsync(this, msg, relationType).ConfigureAwait(false);
                proceed &= ok;
            }
        return proceed;
    }

    private RuleMsg ExecuteAfterAop(RuleMsg msg, Exception? err, string relationType)
    {
        foreach (var a in _aspects.After) if (a.PointCut(this, msg, relationType)) msg = a.After(this, msg, err, relationType);
        return msg;
    }

    // ---- Expression environment ----------------------------------------------------------------------------

    private Dict BaseEnv(RuleMsg msg, bool useMetadata)
    {
        var env = new Dict { [Keys.Global] = Config.Properties.Values() };
        if (_chain is not null) env[Keys.Vars] = _chain.Vars;
        env[Keys.Id] = msg.Id;
        env[Keys.Ts] = msg.Ts;
        env[Keys.Data] = msg.GetData();
        env[Keys.MsgType] = msg.Type;
        env[Keys.DataType] = msg.DataType;
        env[Keys.Msg] = JsonOrText(msg);
        var md = msg.Metadata.ReadOnlyValues();
        if (useMetadata) foreach (var (k, v) in md) env[k] = v;
        env[Keys.Metadata] = md;
        return env;
    }

    internal static object? JsonOrText(RuleMsg msg)
    {
        if (msg.DataType != DataTypes.Json) return msg.GetData();
        try { return msg.GetJsonData(); } catch (RuleGoException) { return msg.GetData(); }
    }

    public Dict GetEnv(RuleMsg msg, bool useMetadata)
    {
        var env = BaseEnv(msg, useMetadata);
        foreach (var id in _chain?.GetNodeDependencies(GetSelfId()) ?? [])
            if (OutputCache.GetNodeRuleMsg(id) is { } m) env[id] = BaseEnv(m, false);
        return env;
    }
}
