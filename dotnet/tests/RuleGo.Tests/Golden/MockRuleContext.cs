namespace RuleGo.Tests.Golden;

/// <summary>Counterpart of Go's test.NodeTestRuleContext: runs one node in isolation.</summary>
internal sealed class MockRuleContext(Config config, Action<RuleMsg, string, Exception?>? callback, Dictionary<string, INode>? children = null, INode? self = null) : IRuleContext
{
    private string _selfId = "";
    private Action? _allDone;
    private readonly Lock _lock = new();

    private Task Emit(RuleMsg msg, string rel, Exception? err)
    {
        callback?.Invoke(msg, rel, err);
        EndFunc?.Invoke(this, msg, err, rel);
        return Task.CompletedTask;
    }

    public Task TellSuccess(RuleMsg msg) => Emit(msg, RelationTypes.Success, null);
    public Task TellFailure(RuleMsg msg, Exception? err) => Emit(msg, RelationTypes.Failure, err);
    public Task TellNext(RuleMsg msg, params string[] relationTypes) { foreach (var r in relationTypes) Emit(msg, r, null); return Task.CompletedTask; }
    public void TellSelf(RuleMsg msg, long delayMs) => _ = Task.Delay((int)delayMs).ContinueWith(async _ => { if (self is not null) await self.OnMsgAsync(this, msg); }, TaskScheduler.Default);
    public Task TellNextOrElse(RuleMsg msg, string defaultRelationType, params string[] relationTypes) => TellNext(msg, relationTypes);

    public Task TellFlow(string ruleChainId, RuleMsg msg, params RuleContextOption[] opts)
    {
        // The options belong to the sub chain, not to this context.
        var sub = new MockRuleContext(config, null);
        foreach (var o in opts) o(sub);
        var (err, rel) = ruleChainId switch
        {
            "" => ((Exception?)new RuleGoException("chainId can not nil"), RelationTypes.Failure),
            "notfound" => (new RuleGoException($"ruleChain id={ruleChainId} not found: {Errors.RuleChainNotFound.Message}", Errors.RuleChainNotFound), RelationTypes.Failure),
            "toTrue" => (null, RelationTypes.True),
            _ => (null, RelationTypes.Success),
        };
        sub.EndFunc?.Invoke(sub, msg, err, rel);
        if (ruleChainId.Length > 0) sub._allDone?.Invoke();
        return Task.CompletedTask;
    }

    public async Task TellNode(Context ctx, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted)
    {
        if (children is not null && children.TryGetValue(nodeId, out var child))
        {
            lock (_lock) _selfId = nodeId;
            await child.OnMsgAsync(new MockRuleContext(config, (m, r, e) => { onEnd?.Invoke(this, m, e, r); onAllNodeCompleted?.Invoke(); }), msg);
            return;
        }
        onEnd?.Invoke(this, msg, new RuleGoException($"node id={nodeId} not found: {Errors.NodeNotFound.Message}", Errors.NodeNotFound), RelationTypes.Failure);
        onAllNodeCompleted?.Invoke();
    }

    public Task TellChainNode(Context ctx, string ruleChainId, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted) => TellNode(ctx, nodeId, msg, skipTellNext, onEnd, onAllNodeCompleted);
    public RuleMsg NewMsg(string msgType, Metadata? metadata, string data) => RuleMsg.New(0, msgType, DataTypes.Json, metadata, data);
    /// <summary>Node id reported by GetSelfId until a TellNode call replaces it.</summary>
    public string SelfId { get => GetSelfId(); set { lock (_lock) _selfId = value; } }
    public INodeCtx? SelfNode { get; set; }
    public INodeCtx? Chain { get; set; }
    /// <summary>Global properties placed in GetEnv, like an engine context does.</summary>
    public Dictionary<string, string>? Global { get; set; }
    public bool RunTasksInline { get; set; }
    public readonly List<(string ChainId, string FlowType, string NodeId, RuleMsg Msg, string Relation, Exception? Err)> DebugEvents = [];

    public string GetSelfId() { lock (_lock) return _selfId; }
    public INodeCtx? Self => SelfNode;
    public INodeCtx? From => null;
    public INodeCtx? RuleChain => Chain;
    public Config Config => config;
    public void SubmitTask(Func<Task> task) { if (RunTasksInline) task().GetAwaiter().GetResult(); else _ = Task.Run(task); }
    public OnEndFunc? EndFunc { get; set; }
    public Context Context { get; set; } = Context.Background;
    public void SetOnAllNodeCompleted(Action? onAllNodeCompleted) => _allDone = onAllNodeCompleted;
    public Task DoOnEnd(RuleMsg msg, Exception? err, string relationType) => Task.CompletedTask;
    public void SetCallbackFunc(string functionName, object? f) { }
    public object? GetCallbackFunc(string functionName) => null;
    public void OnDebug(string ruleChainId, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err)
    {
        lock (DebugEvents) DebugEvents.Add((ruleChainId, flowType, nodeId, msg, relationType, err));
    }
    public void SetExecuteNodes(params NodeRequest[] nodes) { }
    public bool TellCollect(RuleMsg msg, Action<List<WrapperMsg>> cb) { cb([]); return true; }
    public RuleMsg? GetOut() => null;
    public Exception? GetErr() => null;
    public string[]? GetRelationTypes() => null;
    public ICache? GlobalCache => config.Cache;
    public ICache? ChainCache => config.Cache;

    public Dict GetEnv(RuleMsg msg, bool useMetadata)
    {
        object? body = msg.GetData();
        if (msg.DataType == DataTypes.Json) try { body = msg.GetJsonData(); } catch (RuleGoException) { }
        var env = new Dict { ["id"] = msg.Id, ["ts"] = msg.Ts, ["data"] = msg.GetData(), ["msgType"] = msg.Type, ["type"] = msg.Type, ["dataType"] = msg.DataType, ["msg"] = body };
        if (useMetadata) foreach (var (k, v) in msg.Metadata.Values()) env[k] = v;
        env["metadata"] = msg.Metadata.Values();
        if (Global is not null) env["global"] = new Dictionary<string, string>(Global);
        return env;
    }

    public void SetDebugMode(bool debugMode) { }
    public void SetSkipTellNext(bool skip) { }
    public RuleMsg? GetNodeRuleMsg(string nodeId) => null;
}
