namespace RuleGo.Components;

/// <summary>Shared, refreshable reference to a connection registered as a chain resource.</summary>
internal sealed class ConnHolder<T> : IConnectionStatus where T : class
{
    public volatile T? Value;
    private StatusInfo _status;
    private readonly Lock _lock = new();
    public void SetStatus(StatusInfo s) { lock (_lock) _status = s; }
    public StatusInfo ConnectionStatus() { lock (_lock) return _status; }
}

internal interface IRefResolver { object? ResolveRefChain(HashSet<string> visited); }
public interface IBorrower { bool IsBorrower { get; } string RefTarget { get; } }

/// <summary>
/// Owns a lazily created client, or borrows one through <c>ref://id</c> — first from the same chain, then the node pool.
/// Failed creation is not retried until a back-off has passed.
/// </summary>
public sealed class SharedNode<T> : IRefResolver where T : class
{
    private readonly Lock _lock = new();
    private Func<T>? _create;
    private Action<T>? _close;
    private T? _client;
    private Exception? _failure;
    private long _failureTime;
    private IChainCtx? _chain;
    private bool _publish = true;
    private string _nodeId = "";
    private ConnHolder<T>? _holder;
    private bool _registered;
    private StatusInfo _status = new(NodeStatus.None);

    public string NodeType { get; private set; } = "";
    public Config RuleConfig { get; private set; } = new();
    public string InstanceId { get; private set; } = "";
    public TimeSpan InitFailRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
    public bool IsInit => NodeType.Length > 0;
    public bool IsFromPool => InstanceId.Length > 0;
    public bool IsBorrower => InstanceId.Length > 0;
    public string RefTarget => InstanceId;
    public bool Initialized { get { lock (_lock) return _client is not null; } }
    public T? Instance { get { lock (_lock) return _client; } }

    /// <param name="softFail">Keep the node alive when eager creation fails; it retries on first use.</param>
    public void Init(Config config, string nodeType, string resourcePath, bool initNow, Func<T> create, Action<T>? close = null, bool softFail = false)
    {
        (RuleConfig, NodeType, _close) = (config, nodeType, close);
        InstanceId = NodeUtils.GetInstanceId(resourcePath);
        if (IsBorrower) return;
        _create = create;
        if (!initNow) return;
        try
        {
            var c = create();
            lock (_lock) { _client = c; SetStatusLocked(new(NodeStatus.Connected)); }
        }
        catch (Exception e)
        {
            lock (_lock) { _failure = e; _failureTime = Environment.TickCount64; SetStatusLocked(new(NodeStatus.Reconnecting, e.Message)); }
            if (!softFail) throw;
        }
    }

    /// <param name="register">Publish the connection under the node's id. Endpoints pass false: the chain publishes the endpoint itself.</param>
    public void BindChain(Configuration configuration, bool register = true)
    {
        _publish = register;
        _chain = NodeUtils.GetChainCtx(configuration);
        _nodeId = NodeUtils.GetSelfDefinition(configuration).Id;
        lock (_lock) if (_client is not null) RegisterLocked();
    }

    private void RegisterLocked()
    {
        if (!_publish || _chain is null || _nodeId.Length == 0 || _registered) return;
        _holder ??= new();
        _holder.Value = _client;
        _holder.SetStatus(_status);
        _chain.ResourceRegistry.Register(_nodeId, _holder);
        _registered = true;
    }

    public void Refresh(T client)
    {
        lock (_lock)
        {
            _client = client;
            _failure = null;
            if (_holder is not null) _holder.Value = client;
            SetStatusLocked(new(NodeStatus.Connected));
        }
    }

    public T Get() => Get(null);
    object? IRefResolver.ResolveRefChain(HashSet<string> visited) => Get(visited);

    private T Get(HashSet<string>? visited)
    {
        if (IsBorrower) return Borrow(visited);
        if (_create is null) throw NodeUtils.ClientNotInit;
        lock (_lock)
        {
            if (_client is not null) return _client;
            if (_failure is not null && Environment.TickCount64 - _failureTime < InitFailRetryInterval.TotalMilliseconds) throw _failure;
            try
            {
                _client = _create();
                _failure = null;
                RegisterLocked();
                SetStatusLocked(new(NodeStatus.Connected));
                return _client;
            }
            catch (Exception e)
            {
                (_failure, _failureTime) = (e, Environment.TickCount64);
                SetStatusLocked(new(NodeStatus.Reconnecting, e.Message));
                throw;
            }
        }
    }

    private T Borrow(HashSet<string>? visited)
    {
        if (visited is not null && !visited.Add(InstanceId)) throw new RuleGoException($"circular ref:// reference: {InstanceId}");
        if (_chain is not null && FromChain(_chain, visited) is { } own) return own;
        return FromPool();
    }

    /// <summary>A resource the chain has registered, initializing the chain node that owns it first if need be.</summary>
    private T? FromChain(IChainCtx chain, HashSet<string>? visited)
    {
        if (chain.Resources.TryLookup(InstanceId, out var inst)) return Unpack(inst!, visited);
        if (chain.GetNodeById(new(InstanceId)) is not ISharedNodeCtx target) return null;
        InitOwner(target);
        return chain.Resources.TryLookup(InstanceId, out inst) ? Unpack(inst!, visited) : null;
    }

    /// <summary>An owning node registers its resource when initialized; a node that only borrows has nothing to register.</summary>
    private void InitOwner(ISharedNodeCtx target)
    {
        if (target.GetNode() is not { } node || node is IBorrower { IsBorrower: true }) return;
        try { target.GetInstance(); }
        catch (Exception e) { throw Errors.Wrap($"chain node {InstanceId} init", e); }
    }

    private T FromPool()
    {
        if (RuleConfig.NodePool is null) throw NodeUtils.NodePoolNil;
        var p = RuleConfig.NodePool.GetInstance(InstanceId);
        return p as T ?? throw new RuleGoException($"node pool resource {InstanceId} type {p?.GetType().Name} is incompatible");
    }

    private T Unpack(object inst, HashSet<string>? visited)
    {
        if (inst is ConnHolder<T> h) return h.Value ?? throw new RuleGoException($"chain resource {InstanceId} connection is nil");
        object? raw;
        if (inst is IRefResolver r)
        {
            visited ??= [];
            visited.Add(InstanceId);
            raw = r.ResolveRefChain(visited);
        }
        else if (inst is ISharedNode s) raw = s.GetInstance();
        else throw new RuleGoException($"chain resource {InstanceId} type {inst.GetType().Name} is incompatible");
        return raw switch
        {
            T t => t,
            null => throw new RuleGoException($"chain resource {InstanceId} connection is nil"),
            _ => throw new RuleGoException($"chain resource {InstanceId} resolved to {raw.GetType().Name}, incompatible with {NodeType}"),
        };
    }

    public void Close()
    {
        if (IsBorrower) return;
        lock (_lock)
        {
            var client = _client;
            if (_registered && _chain is not null && _holder is not null)
            {
                if (_chain.ResourceRegistry.TryLookup(_nodeId, out var cur) && ReferenceEquals(cur, _holder)) _chain.ResourceRegistry.Unregister(_nodeId);
                _registered = false;
            }
            (_client, _holder, _failure) = (null, null, null);
            SetStatusLocked(new(NodeStatus.Disconnected));
            if (client is null) return;
            if (_close is not null) _close(client);
            else (client as IDisposable)?.Dispose();
        }
    }

    private void SetStatusLocked(StatusInfo s) { _status = s; _holder?.SetStatus(s); }
    public void SetStatus(NodeStatus status, string message = "") { lock (_lock) SetStatusLocked(new(status, message)); }

    public StatusInfo ConnectionStatus()
    {
        if (IsBorrower)
        {
            if (_chain is not null && _chain.Resources.TryLookup(InstanceId, out var inst) && inst is ConnHolder<T> h) return h.ConnectionStatus();
            if (RuleConfig.NodePool?.Get(InstanceId)?.GetNode() is IConnectionStatus s) return s.ConnectionStatus();
        }
        lock (_lock) return _status;
    }
}

public static class Addressing
{
    public static readonly RuleGoException ResourceNotFound = new("ref resource not found in chain or node pool");
    public static readonly RuleGoException NotTargetSender = new("ref resource does not support addressing");

    public static object? Resolve(IResourceLookup? registry, INodePool? pool, string id) =>
        registry is not null && registry.TryLookup(id, out var r) ? r : pool is not null && pool.TryLookup(id, out r) ? r : null;

    public static object? Resolve(IRuleContext ctx, INodePool? pool, string id) => Resolve((ctx.RuleChain as IChainCtx)?.Resources, pool, id);

    public static T? LoadConn<T>(IResourceLookup? registry, INodePool? pool, string id) where T : class => (Resolve(registry, pool, id) as ConnHolder<T>)?.Value;

    public static (int Sent, int Failed) SendToRefTarget(IRuleContext ctx, INodePool? pool, string id, string target, byte[] data)
    {
        var inst = Resolve(ctx, pool, id) ?? throw new RuleGoException($"{ResourceNotFound.Message}: ref://{id}", ResourceNotFound);
        return inst is ITargetSender s ? s.SendToTarget(target, data) : throw new RuleGoException($"{NotTargetSender.Message}: ref://{id} type {inst.GetType().Name}", NotTargetSender);
    }
}

/// <summary>A send target that may be a literal or a ${} template.</summary>
public sealed class TargetResolver
{
    private readonly Template? _template;
    public string Literal { get; }
    public bool IsEmpty => Literal.Length == 0;

    public TargetResolver(string cfg)
    {
        Literal = cfg;
        if (cfg.Length == 0) return;
        try { _template = Template.Create(cfg); } catch (RuleGoException) { }
    }

    public string Resolve(IRuleContext ctx, RuleMsg msg) => _template?.ExecuteAsString(_template.HasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null) ?? Literal;
}
