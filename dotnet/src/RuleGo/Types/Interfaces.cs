namespace RuleGo.Types;

public delegate void OnEndFunc(IRuleContext? ctx, RuleMsg msg, Exception? err, string relationType);
public delegate void OnDebugFunc(string ruleChainId, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err);
public delegate void RuleContextOption(IRuleContext ctx);
public delegate void RuleEngineOption(IRuleEngine engine);

public readonly record struct RuleNodeId(string Id, ComponentType Type = ComponentType.Node);
public readonly record struct RuleNodeRelation(RuleNodeId InId, RuleNodeId OutId, string RelationType);
public sealed record Script(string Type, object? Content);

/// <summary>A rule node component. Implementations are prototypes: the registry calls <see cref="New"/> per use.</summary>
public interface INode
{
    string Type { get; }
    INode New();
    /// <summary>Prepares the node. Throws when the configuration is invalid.</summary>
    void Init(Config ruleConfig, Configuration configuration);
    ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg);
    void Destroy();
}

/// <summary>Convenience base for nodes: no-op Init/Destroy, and a synchronous hook.</summary>
public abstract class NodeBase : INode
{
    public abstract string Type { get; }
    public abstract INode New();
    public virtual void Init(Config ruleConfig, Configuration configuration) { }
    public virtual ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        OnMsg(ctx, msg);
        return ValueTask.CompletedTask;
    }
    protected virtual void OnMsg(IRuleContext ctx, RuleMsg msg) { }
    public virtual void Destroy() { }
}

public interface INodeCtx : INode
{
    Config Config { get; }
    bool IsDebugMode { get; }
    RuleNodeId GetNodeId();
    void ReloadSelf(string def);
    INodeCtx? GetNodeById(RuleNodeId nodeId);
    string Dsl();
}

public interface IChainCtx : INodeCtx
{
    void ReloadChild(RuleNodeId nodeId, string def);
    RuleChain Definition { get; }
    IRuleEnginePool GetRuleEnginePool();
    void AddNodeDependency(string nodeId, string dependentNodeId);
    IResourceLookup Resources { get; }
    IResourceRegistry ResourceRegistry { get; }
}

public interface IChainStatuses { Dictionary<string, StatusInfo> Statuses(); }
public interface IConnectionStatus { StatusInfo ConnectionStatus(); }

public interface IResourceLookup { bool TryLookup(string id, out object? resource); }
public interface IResourceRegistry : IResourceLookup
{
    void Register(string id, object resource);
    void Unregister(string id);
}

public interface ITargetSender { (int Sent, int Failed) SendToTarget(string target, byte[] data); }

/// <summary>Run request for one node. Null relation types run the node itself; otherwise run what follows it.</summary>
public sealed record NodeRequest(string NodeId, string[]? RelationTypes = null, RuleMsg? Msg = null)
{
    public static NodeRequest Execute(string nodeId, RuleMsg? msg = null) => new(nodeId, null, msg);
    public static NodeRequest ExecuteNext(string nodeId, params string[] relationTypes) => new(nodeId, relationTypes);
    public static NodeRequest ExecuteNext(string nodeId, RuleMsg msg, params string[] relationTypes) => new(nodeId, relationTypes, msg);
}

/// <summary>
/// Per-message, per-node execution context. Tell* methods return a task that completes once inline
/// dispatch has finished; it is safe to ignore.
/// </summary>
public interface IRuleContext
{
    Task TellSuccess(RuleMsg msg);
    Task TellFailure(RuleMsg msg, Exception? err);
    Task TellNext(RuleMsg msg, params string[] relationTypes);
    void TellSelf(RuleMsg msg, long delayMs);
    Task TellNextOrElse(RuleMsg msg, string defaultRelationType, params string[] relationTypes);
    Task TellFlow(string ruleChainId, RuleMsg msg, params RuleContextOption[] opts);
    Task TellNode(Context ctx, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted);
    Task TellChainNode(Context ctx, string ruleChainId, string nodeId, RuleMsg msg, bool skipTellNext, OnEndFunc? onEnd, Action? onAllNodeCompleted);
    RuleMsg NewMsg(string msgType, Metadata? metadata, string data);
    string GetSelfId();
    INodeCtx? Self { get; }
    INodeCtx? From { get; }
    INodeCtx? RuleChain { get; }
    Config Config { get; }
    void SubmitTask(Func<Task> task);
    OnEndFunc? EndFunc { get; set; }
    Context Context { get; set; }
    void SetOnAllNodeCompleted(Action? onAllNodeCompleted);
    /// <summary>
    /// Ends this branch and calls the end callback. No error with an empty relation or <see cref="RelationTypes.Suspend"/> marks the
    /// node as stopped: a later run resumes it, and a join downstream keeps waiting for it.
    /// </summary>
    Task DoOnEnd(RuleMsg msg, Exception? err, string relationType);
    void SetCallbackFunc(string functionName, object? f);
    object? GetCallbackFunc(string functionName);
    void OnDebug(string ruleChainId, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err);
    void SetExecuteNodes(params NodeRequest[] nodes);
    /// <summary>Collects a join arrival. Returns true for the first arrival, which owns the callback.</summary>
    bool TellCollect(RuleMsg msg, Action<List<WrapperMsg>> callback);
    RuleMsg? GetOut();
    Exception? GetErr();
    string[]? GetRelationTypes();
    ICache? GlobalCache { get; }
    ICache? ChainCache { get; }
    Dict GetEnv(RuleMsg msg, bool useMetadata);
    void SetDebugMode(bool debugMode);
    void SetSkipTellNext(bool skip);
    RuleMsg? GetNodeRuleMsg(string nodeId);
}

/// <summary>Options for a single message execution.</summary>
public static class Options
{
    public static RuleContextOption OnEnd(OnEndFunc f) => c => c.EndFunc = f;
    public static RuleContextOption WithContext(Context ctx) => c => c.Context = ctx;
    public static RuleContextOption OnAllNodeCompleted(Action f) => c => c.SetOnAllNodeCompleted(f);
    public static RuleContextOption OnRuleChainCompleted(Action<IRuleContext, RuleChainRunSnapshot> f) => c => c.SetCallbackFunc(Keys.CallbackOnRuleChainCompleted, f);
    public static RuleContextOption OnNodeCompleted(Action<IRuleContext, RuleNodeRunLog> f) => c => c.SetCallbackFunc(Keys.CallbackOnNodeCompleted, f);
    public static RuleContextOption OnNodeDebug(OnDebugFunc f) => c => c.SetCallbackFunc(Keys.CallbackDebug, f);
    public static RuleContextOption DebugMode(bool on) => c => c.SetDebugMode(on);
    public static RuleContextOption SkipTellNext() => c => c.SetSkipTellNext(true);

    public static RuleContextOption StartNode(params string[] nodeIds) => c =>
    {
        if (nodeIds.Length > 0) c.SetExecuteNodes([.. nodeIds.Select(id => NodeRequest.Execute(id))]);
    };

    public static RuleContextOption TellNext(string fromNodeId, params string[] relationTypes) => c =>
    {
        if (fromNodeId.Length > 0) c.SetExecuteNodes(NodeRequest.ExecuteNext(fromNodeId, relationTypes));
    };

    public static RuleContextOption RestoreNodes(params NodeRequest[] nodes) => c => c.SetExecuteNodes(nodes);

    // Engine options
    public static RuleEngineOption WithConfig(Config config) => e => e.SetConfig(config);
    public static RuleEngineOption WithAspects(params IAspect[] aspects) => e => e.SetAspects(aspects);
    public static RuleEngineOption WithRuleEnginePool(IRuleEnginePool pool) => e => e.SetRuleEnginePool(pool);
    public static RuleEngineOption WithMaxReloadWaiters(long max) => e => e.SetMaxReloadWaiters(max);

    /// <summary>
    /// Runs the definition as one of several instances with its own vars. They override the chain's vars before nodes and endpoints
    /// are built; the chain id becomes the engine id, so instances do not share endpoints or timers and are found by engine id only;
    /// a <c>${vars.x}</c> without a value fails the load. A reload keeps the vars unless it is given new ones.
    /// </summary>
    public static RuleEngineOption WithVars(IReadOnlyDictionary<string, string>? vars) => e =>
    {
        if (e is not IInstanceVars instance) throw new RuleGoException("WithVars: engine does not support instance vars");
        instance.SetInstanceVars(vars);
    };
}

public interface IJsEngine
{
    object? Execute(IRuleContext? ctx, string functionName, params object?[] args);
    void Stop();
}

public interface IParser
{
    RuleChain DecodeRuleChain(string dsl);
    RuleNode DecodeRuleNode(string dsl);
    string EncodeRuleChain(RuleChain def);
    string EncodeRuleNode(RuleNode def);
}

/// <summary>Task pool. Submit throws when the pool cannot accept more work.</summary>
public interface ITaskPool
{
    void Submit(Func<Task> task);
    void Release();
}

public interface IPluginRegistry
{
    void Init();
    IReadOnlyList<INode> Components();
}

public interface IComponentRegistry
{
    void Register(INode node);
    void RegisterPlugin(string name, string file);
    void Unregister(string componentType);
    INode NewNode(string nodeType);
    Dictionary<string, INode> GetComponents();
    ComponentFormList GetComponentForms();
}

public sealed class Callbacks
{
    public Action<string, string>? OnNew { get; set; }
    public Action<string, string, string>? OnUpdated { get; set; }
    public Action<string>? OnDeleted { get; set; }
}

public interface IRuleEngine
{
    string Id { get; }
    void SetConfig(Config config);
    void SetAspects(params IAspect[] aspects);
    void SetRuleEnginePool(IRuleEnginePool pool);
    void Reload(params RuleEngineOption[] opts);
    void ReloadSelf(string def, params RuleEngineOption[] opts);
    void ReloadChild(string ruleNodeId, string dsl);
    string? Dsl();
    RuleChain Definition { get; }
    IChainCtx? RootRuleChainCtx { get; }
    string? NodeDsl(RuleNodeId chainId, RuleNodeId childNodeId);
    bool Initialized { get; }
    bool IsShuttingDown { get; }
    /// <summary>Stops the engine, waiting for in-flight messages until the context deadline (10s by default).</summary>
    Task StopAsync(Context? ctx = null);
    /// <summary>Processes a message asynchronously; returns once it has been dispatched.</summary>
    void OnMsg(RuleMsg msg, params RuleContextOption[] opts);
    /// <summary>Processes a message and completes when every branch has finished.</summary>
    Task OnMsgAndWaitAsync(RuleMsg msg, params RuleContextOption[] opts);
    IRuleContext? RootRuleContext { get; }
    EngineMetrics? GetMetrics();
    void SetMaxReloadWaiters(long maxWaiters);
}

/// <summary>An engine that can run one definition as many instances with their own vars (<see cref="Options.WithVars"/>).</summary>
public interface IInstanceVars
{
    /// <summary>Replaces the instance vars from the next load or reload on. Null or empty binds none; an engine once bound stays an instance.</summary>
    void SetInstanceVars(IReadOnlyDictionary<string, string>? vars);
    /// <summary>A copy of the instance vars; null for a plain engine.</summary>
    Dictionary<string, string>? Vars { get; }
}

public interface IRuleEnginePool
{
    void Load(string folderPath, params RuleEngineOption[] opts);
    IRuleEngine New(string id, string dsl, params RuleEngineOption[] opts);
    IRuleEngine? Get(string id);
    void Del(string id);
    void Stop();
    void OnMsg(RuleMsg msg);
    void Reload(params RuleEngineOption[] opts);
    IEnumerable<KeyValuePair<string, IRuleEngine>> Entries { get; }
}

public interface ICache
{
    /// <param name="ttl">Go duration such as "10m"; empty means no expiry.</param>
    void Set(string key, object? value, string ttl = "");
    /// <summary>Throws <see cref="Errors.CacheMiss"/> when absent or expired.</summary>
    object? Get(string key);
    bool Has(string key);
    void Delete(string key);
    void DeleteByPrefix(string prefix);
    Dict GetByPrefix(string prefix);
}

public interface ISharedNode : INode
{
    object? GetInstance();
    /// <summary>As <see cref="GetInstance"/>, without blocking while the instance is being opened. A node that connects asynchronously should implement it.</summary>
    ValueTask<object?> GetInstanceAsync() => new(GetInstance());
}

public interface ISharedNodeCtx : INodeCtx
{
    object? GetInstance();
    ValueTask<object?> GetInstanceAsync() => new(GetInstance());
    object? GetNode();
}

public interface INodePool : IResourceLookup
{
    INodePool Load(string dsl);
    INodePool LoadFromRuleChain(RuleChain def);
    ISharedNodeCtx NewFromEndpoint(EndpointDsl def);
    ISharedNodeCtx NewFromRuleNode(RuleNode def);
    ISharedNodeCtx AddNode(INode node);
    ISharedNodeCtx? Get(string id);
    object? GetInstance(string id);
    ValueTask<object?> GetInstanceAsync(string id) => new(GetInstance(id));
    void Del(string id);
    void Stop();
    IReadOnlyList<ISharedNodeCtx> GetAll();
    Dictionary<string, List<RuleNode>> GetAllDef();
}

public sealed record McpToolDefinition(string Name, string Description, string InputSchema);

public interface IMcpToolProvider
{
    IReadOnlyList<McpToolDefinition> ListToolDefinitions();
    Task<string> CallToolAsync(Context ctx, string toolName, Dict args);
}

public sealed class EngineMetrics
{
    private long _current, _total, _failed, _success;
    public long Current => Interlocked.Read(ref _current);
    public long Total => Interlocked.Read(ref _total);
    public long Failed => Interlocked.Read(ref _failed);
    public long Success => Interlocked.Read(ref _success);
    public void IncrementCurrent() => Interlocked.Increment(ref _current);
    public void DecrementCurrent() => Interlocked.Decrement(ref _current);
    public void IncrementTotal() => Interlocked.Increment(ref _total);
    public void IncrementFailed() => Interlocked.Increment(ref _failed);
    public void IncrementSuccess() => Interlocked.Increment(ref _success);
    /// <summary>An independent snapshot.</summary>
    public EngineMetrics Get() => new() { _current = Current, _total = Total, _failed = Failed, _success = Success };
    public void Reset()
    {
        Interlocked.Exchange(ref _current, 0); Interlocked.Exchange(ref _total, 0);
        Interlocked.Exchange(ref _failed, 0); Interlocked.Exchange(ref _success, 0);
    }
}
