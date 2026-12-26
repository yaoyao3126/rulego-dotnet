namespace RuleGo.Engine;

internal enum JoinArrival { First, Waiting, Dropped }

/// <summary>
/// A node collecting its incoming branches. Owner is the context of the first arrival, which sends the continuation;
/// Predecessors maps each node wired into it to that node and everything upstream of it.
/// </summary>
internal sealed record PendingJoin(string NodeId, string LcaNodeId, IReadOnlyDictionary<string, string[]> Predecessors,
    DefaultRuleContext Owner, Action<List<WrapperMsg>> Callback);

/// <summary>Tracks executed nodes and pending joins for one message execution.</summary>
internal sealed class ContextObserver
{
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, bool> _executed = new();
    private readonly ConcurrentDictionary<string, bool> _stopped = new();
    private readonly Dictionary<string, List<WrapperMsg>> _arrivals = [];
    private readonly Dictionary<string, PendingJoin> _pending = [];
    private readonly HashSet<string> _fired = [];
    private readonly HashSet<DefaultRuleContext> _heldCompletions = [];
    private int _unsettledJoins;
    private volatile bool _hasJoins;

    /// <summary>Records an arrival; the first one registers the join. The join fires here when nothing more can reach it.</summary>
    public JoinArrival Arrive(PendingJoin join, WrapperMsg arrival)
    {
        JoinArrival result;
        List<WrapperMsg>? collected = null;
        lock (_lock)
        {
            if (_pending.TryGetValue(join.NodeId, out var registered)) (join, result) = (registered, JoinArrival.Waiting);
            else if (_arrivals.ContainsKey(join.NodeId)) return JoinArrival.Dropped;
            else
            {
                _pending[join.NodeId] = join;
                _arrivals[join.NodeId] = [];
                _hasJoins = true;
                // Before firing: a continuation told inside the callback may finish before this call returns.
                join.Owner.ExpectContinuation();
                _unsettledJoins++;
                result = JoinArrival.First;
            }
            _arrivals[join.NodeId].Add(arrival);
            if (Ready(join)) collected = Consume(join);
        }
        if (collected is not null) Fire(join, collected);
        return result;
    }

    /// <summary>
    /// Every predecessor delivered; or the common ancestor has drained and no missing predecessor can still deliver, because
    /// neither it nor anything upstream of it is collecting or stopped to wait for an outside trigger.
    /// </summary>
    private bool Ready(PendingJoin join)
    {
        var delivered = _arrivals[join.NodeId].Select(w => w.NodeId).ToHashSet();
        if (join.Predecessors.Count > 0 && join.Predecessors.Keys.All(delivered.Contains)) return true;
        if (join.LcaNodeId.Length == 0 || !_executed.ContainsKey(join.LcaNodeId)) return false;
        return !join.Predecessors.Any(p => !delivered.Contains(p.Key) && p.Value.Any(n => Collecting(n) || _stopped.ContainsKey(n)));
    }

    /// <summary>The node has collected in this run and its continuation has not drained. Such a node is invisible to the counts of its ancestors.</summary>
    private bool Collecting(string nodeId) => (_fired.Contains(nodeId) || _pending.ContainsKey(nodeId)) && !_executed.ContainsKey(nodeId);

    /// <summary>
    /// The node ended its branch without routing on. The mark lasts for the run: a continuation in the same run is not
    /// counted by its ancestors either, and a predecessor that delivers is no longer looked up here.
    /// </summary>
    public void Stopped(string nodeId) => _stopped.TryAdd(nodeId, true);

    public void ExecutedNode(string nodeId)
    {
        _executed.TryAdd(nodeId, true);
        if (!_hasJoins) return;
        (PendingJoin Join, List<WrapperMsg> Collected)[] ready;
        lock (_lock) ready = [.. _pending.Values.Where(Ready).ToArray().Select(j => (j, Consume(j)))];
        foreach (var (join, collected) in ready) Fire(join, collected);
    }

    /// <summary>Marks the join fired. Under the lock, so <see cref="SettleArrival"/> cannot close the owner's edge past it.</summary>
    private List<WrapperMsg> Consume(PendingJoin join)
    {
        _pending.Remove(join.NodeId);
        _fired.Add(join.NodeId);
        return [.. _arrivals[join.NodeId]];
    }

    /// <summary>
    /// Counts the continuation as in flight, then runs the callback. Outside the lock: a callback that tells its next node
    /// directly can run the whole continuation, which comes back here to fire other joins.
    /// </summary>
    private static void Fire(PendingJoin join, List<WrapperMsg> collected)
    {
        // The join gave up (timeout) before its last predecessor came: nobody is left to continue.
        if (join.Owner.IsSealed) return;
        join.Owner.OpenEdge();
        try { join.Callback(collected); }
        catch (Exception e)
        {
            // This runs on whichever branch arrived last, so nothing else would close the edge just opened.
            join.Owner.Abandon();
            join.Owner.Config.Logger?.Error($"node {join.NodeId} collect callback failed: {e}");
        }
    }

    /// <summary>An arrival ends its branch, except the owner's when the join has fired: then its continuation is in flight.</summary>
    public void SettleArrival(DefaultRuleContext ctx, string joinId)
    {
        bool closed;
        lock (_lock) closed = !(ctx.OwnsJoin && _fired.Contains(joinId)) && ctx.CloseEdge();
        if (closed) ctx.Parent?.ChildDone();
    }

    /// <summary>A drained subtree is complete only when no join is unsettled, since one may still continue; until then its callback is held.</summary>
    public void CompleteSubtree(DefaultRuleContext ctx)
    {
        lock (_lock)
            if (_unsettledJoins > 0) { _heldCompletions.Add(ctx); return; }
        ctx.FireCompletion();
    }

    /// <summary>One join settled. The last one releases held completions; a context in flight again completes when it next drains.</summary>
    public void ContinuationSettled()
    {
        DefaultRuleContext[] released;
        lock (_lock)
        {
            if (--_unsettledJoins > 0) return;
            released = [.. _heldCompletions.Where(c => c.IsDrained)];
            _heldCompletions.Clear();
        }
        foreach (var ctx in released) ctx.FireCompletion();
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

public sealed class DefaultRuleContext : IRuleContext, IStateScopeSource
{
    private readonly RuleChainCtx? _chain;
    private readonly ITaskPool? _pool;
    private readonly NodeAspects _aspects;
    private readonly ContextObserver _observer;
    private RuleMsg? _out;
    private int _subtree = EdgeOpen, _continuation, _completed, _debugOverride;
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
    /// <summary>The message this context's node is processing.</summary>
    private RuleMsg? _inMsg;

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

    /// <summary>For running one component on a message without a chain: its Tell* calls end the flow instead of dispatching to itself.</summary>
    public void AsTerminal(RuleMsg msg) => (IsFirst, _inMsg) = (false, msg);

    internal DefaultRuleContext Next(INodeCtx node) => new(this, node);
    internal RuleChainCtx? Chain => _chain;

    public Task TellSuccess(RuleMsg msg) => TellOrElse(msg, null, "", [RelationTypes.Success]);
    public Task TellFailure(RuleMsg msg, Exception? err) => TellOrElse(msg, err, "", [RelationTypes.Failure]);
    public Task TellNext(RuleMsg msg, params string[] relationTypes) => TellOrElse(msg, null, "", relationTypes);
    public Task TellNextOrElse(RuleMsg msg, string defaultRelationType, params string[] relationTypes) => TellOrElse(msg, null, defaultRelationType, relationTypes);

    public void TellSelf(RuleMsg msg, long delayMs) => _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromMilliseconds(delayMs)).ConfigureAwait(false);
        _inMsg = msg;
        try { if (Self is not null) await Self.OnMsgAsync(this, msg).ConfigureAwait(false); }
        catch (Exception e) { await FailNode(Self!, this, msg, e, "").ConfigureAwait(false); }
    });

    public bool TellCollect(RuleMsg msg, Action<List<WrapperMsg>> callback)
    {
        var selfId = GetSelfId();
        var fromId = From?.GetNodeId().Id ?? "";
        var lca = "";
        IReadOnlyDictionary<string, string[]> predecessors = new Dictionary<string, string[]>();
        if (_chain is not null && Self is not null)
        {
            var id = Self.GetNodeId();
            lca = _chain.GetLca(id)?.Id ?? "";
            predecessors = _chain.Predecessors(id);
        }
        var state = _observer.Arrive(new(selfId, lca, predecessors, this, callback), new(msg, Err?.Message ?? "", fromId));
        if (state == JoinArrival.Dropped) Config.Logger?.Warn($"join node {selfId} already completed, message from {fromId} dropped");
        _observer.SettleArrival(this, selfId);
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

    private static bool Suspends(Exception? err, string relationType) => err is null && relationType is "" or RelationTypes.Suspend;

    private bool IsEndNode => Self?.Type == Keys.NodeTypeEnd;

    /// <summary>In a chain with end nodes only those end it, and failures if so configured.</summary>
    private bool ReportsEnd(string relationType) =>
        _chain is null || !HasEndNode || IsEndNode || (Config.OnEndWithFailure && relationType == RelationTypes.Failure);

    private void CallEnd(OnEndFunc? callback, RuleMsg msg, Exception? err, string relationType)
    {
        try { callback?.Invoke(this, msg, err, relationType); }
        catch (Exception e) { Config.Logger?.Error($"OnEnd callback failed: {e}"); }
    }

    public Task DoOnEnd(RuleMsg msg, Exception? err, string relationType)
    {
        // Before the count settles: draining lets joins downstream decide whether to wait for this branch.
        if (Suspends(err, relationType) && Self is not null) _observer.Stopped(GetSelfId());
        var (configEnd, ctxEnd) = (Config.OnEnd, EndFunc);
        if (configEnd is not null || ctxEnd is not null)
        {
            var copy = msg.Copy();
            void Fire()
            {
                if (!ReportsEnd(relationType)) return;
                CallEnd(configEnd, copy, err, relationType);
                CallEnd(ctxEnd, copy, err, relationType);
            }
            if (relationType == RelationTypes.Stream)
            {
                Fire();
                if (msg.Metadata.Has(Keys.StreamStart)) ChildDone();
            }
            else SubmitTask(() => { Fire(); ChildDone(); return Task.CompletedTask; });
        }
        else ChildDone();
        if (IsEndNode) ExecuteAfterAop(msg, err, relationType);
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
    // Each context has an edge to its parent. While the edge is open the subtree is in flight and counted by the parent;
    // opening and closing it each report upwards exactly once. An ordinary node opens it on creation and closes it when its
    // children are done. A collecting node closes it on arrival (its branch ends there), opens it again when the join fires,
    // and is sealed once the continuation has drained, so that a late predecessor cannot put it back in flight.

    // One word holds the children in flight (high bits) and both flags: draining and going back in flight can race, and
    // either the count or the flags alone would then be misread. A leaf that ends without telling leaves the count negative.
    private const int EdgeOpen = 1, Sealed = 2, OneChild = 4;
    private const int ContinuationDue = 1, ContinuationSettled = 2;

    private static bool HasChildren(int subtree) => subtree >= OneChild;
    internal bool IsDrained => (Volatile.Read(ref _subtree) & EdgeOpen) == 0;
    internal bool IsSealed => (Volatile.Read(ref _subtree) & Sealed) != 0;
    /// <summary>Whether this context was the first arrival at a join, and so sends its continuation.</summary>
    internal bool OwnsJoin => Volatile.Read(ref _continuation) != 0;
    internal void ExpectContinuation() => Volatile.Write(ref _continuation, ContinuationDue);

    /// <summary>For a restored run, whose children are not dispatched by this context.</summary>
    internal void SetPendingChildren(int n) => Volatile.Write(ref _subtree, n * OneChild | EdgeOpen);

    internal void ChildReady(RuleMsg msg, string relationType)
    {
        if (relationType != RelationTypes.Stream || msg.Metadata.Has(Keys.StreamStart)) ChildInFlight();
    }

    private void ChildInFlight()
    {
        Interlocked.Add(ref _subtree, OneChild);
        OpenEdge();
    }

    internal void OpenEdge()
    {
        while (Volatile.Read(ref _subtree) is var state && (state & (EdgeOpen | Sealed)) == 0)
            if (Interlocked.CompareExchange(ref _subtree, state | EdgeOpen, state) == state) { Parent?.ChildInFlight(); return; }
    }

    /// <summary>Closes the edge if it is open and no child is in flight, setting <paramref name="flag"/> with it.</summary>
    internal bool CloseEdge(int flag = 0)
    {
        while (Volatile.Read(ref _subtree) is var state && !HasChildren(state) && (state & EdgeOpen) != 0)
            if (Interlocked.CompareExchange(ref _subtree, state & ~EdgeOpen | flag, state) == state) return true;
        return false;
    }

    internal void ChildDone()
    {
        if (HasChildren(Interlocked.Add(ref _subtree, -OneChild))) return;
        var continuation = Volatile.Read(ref _continuation) == ContinuationDue;
        if (!CloseEdge(continuation ? Sealed : 0)) return;
        OnSubtreeDrained();
        if (continuation) SettleContinuation();
    }

    private void MarkExecuted()
    {
        var id = GetSelfId();
        if (Parent is null || id != Parent.GetSelfId()) _observer.ExecutedNode(id);
    }

    /// <summary>Runs again if the context was reopened (a join's continuation, TellSelf) and drained again.</summary>
    private void OnSubtreeDrained()
    {
        Parent?.ChildDone();
        MarkExecuted();
        if (AllNodeCompleted is not null) _observer.CompleteSubtree(this);
    }

    internal void FireCompletion()
    {
        if (Interlocked.CompareExchange(ref _completed, 1, 0) == 0) AllNodeCompleted!();
    }

    private void SettleContinuation()
    {
        if (Interlocked.CompareExchange(ref _continuation, ContinuationSettled, ContinuationDue) == ContinuationDue) _observer.ContinuationSettled();
    }

    /// <summary>
    /// The node will not continue the join it owns (it threw, or returned after cancellation). Otherwise completion would be
    /// held and joins downstream would wait for good. With children still in flight, they settle it when they finish.
    /// </summary>
    internal void Abandon()
    {
        if (Volatile.Read(ref _continuation) != ContinuationDue || HasChildren(Volatile.Read(ref _subtree))) return;
        Interlocked.Or(ref _subtree, Sealed);
        if (CloseEdge()) OnSubtreeDrained(); else MarkExecuted();
        SettleContinuation();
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
        DefaultRuleContext? next = null;
        try
        {
            if (Refusal(msg, node) is { } refused) { await DoOnEnd(msg, refused, RelationTypes.Failure).ConfigureAwait(false); return; }
            OutputCache.StoreNodeOutput(GetSelfId(), msg);
            next = Next(node);
            next._inMsg = msg;
            if (!await next.ExecuteAroundAop(msg, relationType).ConfigureAwait(false)) { ChildDone(); return; }
            next.RelationTypeList = [relationType];
            // Deep synchronous chains would otherwise grow the stack without bound.
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) await Task.Yield();
            await node.OnMsgAsync(next, msg).ConfigureAwait(false);
            // A component may return without a word once its context is cancelled; the join it owns then never fires.
            if (Context.Err is not null) next.Abandon();
        }
        catch (Exception e)
        {
            if (next is not null)
            {
                // FailNode ends the failure as one more child of this context, so nothing completes before it is reported.
                // The edge to next settles by itself: here, or when the children it had already told are done.
                ChildInFlight();
                next.Abandon();
                if (next.CloseEdge()) ChildDone();
            }
            await FailNode(node, this, msg, e, relationType).ConfigureAwait(false);
        }
    }

    /// <summary>Why the message may not reach the node: the context is cancelled, or the message has used up its hops. Null when it may.</summary>
    private RuleGoException? Refusal(RuleMsg msg, INodeCtx node)
    {
        if (Context.Err is { } cancelled) return Errors.Wrap("processing cancelled", cancelled);
        if (Config.MsgMaxHops is not (> 0 and var limit) || msg.BumpHops(limit) is not { Exceeded: true } hop) return null;
        var err = new RuleGoException($"{Errors.MsgHopBudgetExceeded.Message}: message {msg.Id} exceeded max hops {limit} (chain={_chain?.Id.Id}, node={node.GetNodeId().Id})", Errors.MsgHopBudgetExceeded);
        if (hop.First) Config.Logger?.Error($"{err.Message}, terminate it to prevent infinite loop");
        return err;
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
        // After the metadata keys: a scope wins over one of the same name.
        if (Config.StateScopes is { Count: > 0 }) foreach (var (k, v) in StateScopes(msg)) env[k] = v;
        return env;
    }

    /// <summary>The host's scopes for the message this context's node is processing.</summary>
    public Dict StateScopes() => _inMsg is { } msg ? StateScopes(msg) : [];

    private Dict StateScopes(RuleMsg msg)
    {
        var query = new StateQuery(_chain?.Vars ?? [], msg.Metadata.ReadOnlyValues());
        var scopes = new Dict();
        foreach (var (name, provider) in Config.StateScopes ?? [])
            // Expressions read IDictionary; every map in the framework is one, a host's own class may not be.
            scopes[name] = provider.Get(Context, query) switch { null => new Dict(), System.Collections.IDictionary map => map, var other => new Dict(other) };
        return scopes;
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
