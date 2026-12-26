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

internal interface IRefResolver { ValueTask<object?> ResolveRefChainAsync(HashSet<string> visited); }
public interface IBorrower { bool IsBorrower { get; } string RefTarget { get; } }

/// <summary>
/// Owns a lazily created client, or borrows one through <c>ref://id</c> — first from the same chain, then the node pool.
/// Failed creation is not retried until a back-off has passed. Callers that arrive while the client is being opened share that
/// one attempt; on a message's path wait with <see cref="GetAsync"/>, which holds no thread the attempt may need to finish.
/// </summary>
public sealed class SharedNode<T> : IRefResolver where T : class
{
    /// <summary>One attempt to open the client. It counts only while it is the current one; closing or refreshing the node drops it.</summary>
#pragma warning disable CA1001 // The source has no timer or wait handle to release, and Close may still cancel an attempt that has just ended.
    private sealed class Attempt
#pragma warning restore CA1001
    {
        private readonly CancellationTokenSource _dropped = new();
        private readonly TaskCompletionSource<T> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Dropped => _dropped.Token;
        public Task<T> Result => _result.Task;
        public void Succeed(T client) => _result.TrySetResult(client);
        public void Fail(Exception e) => _result.TrySetException(e);
        public void Cancel() => _dropped.Cancel();
    }

    private readonly Lock _lock = new();
    private Func<CancellationToken, Task<T>>? _open;
    private Action<T>? _close;
    private T? _client;
    private Attempt? _attempt;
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

    /// <summary>For a client that opens on the calling thread. One opened asynchronously goes through <see cref="InitAsyncOpen"/>.</summary>
    /// <param name="softFail">Keep the node alive when eager creation fails; it retries on first use.</param>
    public void Init(Config config, string nodeType, string resourcePath, bool initNow, Func<T> create, Action<T>? close = null, bool softFail = false) =>
        InitAsyncOpen(config, nodeType, resourcePath, initNow, _ => Task.FromResult(create()), close, softFail);

    /// <param name="open">Opens the client. The token is cancelled when the node is closed meanwhile.</param>
    /// <param name="softFail">Keep the node alive when eager creation fails; it retries on first use.</param>
    public void InitAsyncOpen(Config config, string nodeType, string resourcePath, bool initNow, Func<CancellationToken, Task<T>> open, Action<T>? close = null, bool softFail = false)
    {
        (RuleConfig, NodeType, _close) = (config, nodeType, close);
        InstanceId = NodeUtils.GetInstanceId(resourcePath);
        if (IsBorrower) return;
        _open = open;
        if (!initNow) return;
        try
        {
            var c = open(CancellationToken.None).GetAwaiter().GetResult();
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

    /// <summary>Installs a client opened elsewhere. An attempt under way is dropped and its callers get this client.</summary>
    public void Refresh(T client)
    {
        Attempt? dropped;
        lock (_lock)
        {
            (dropped, _attempt) = (_attempt, null);
            _client = client;
            _failure = null;
            if (_holder is not null) _holder.Value = client;
            SetStatusLocked(new(NodeStatus.Connected));
        }
        dropped?.Succeed(client);
        dropped?.Cancel();
    }

    /// <summary>As <see cref="GetAsync"/>, blocking the caller while the client is being opened. Not for a message's path: enough blocked pool threads stall the open they wait for.</summary>
    public T Get() => GetAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The client, opened or borrowed first if need be.</summary>
    public ValueTask<T> GetAsync() => GetAsync(null);
    async ValueTask<object?> IRefResolver.ResolveRefChainAsync(HashSet<string> visited) => await GetAsync(visited).ConfigureAwait(false);

    private async ValueTask<T> GetAsync(HashSet<string>? visited) =>
        IsBorrower ? await BorrowAsync(visited).ConfigureAwait(false) : await OwnAsync().ConfigureAwait(false);

    private ValueTask<T> OwnAsync()
    {
        if (_open is null) throw NodeUtils.ClientNotInit;
        Attempt attempt;
        lock (_lock)
        {
            if (_client is not null) return new(_client);
            if (_attempt is not null) return new(_attempt.Result);
            if (_failure is not null && Environment.TickCount64 - _failureTime < InitFailRetryInterval.TotalMilliseconds) throw _failure;
            attempt = _attempt = new();
        }
        _ = RunAsync(attempt);
        return new(attempt.Result);
    }

    /// <summary>
    /// Replaces a client that turned out to be dead, without the back-off of a failed first open. Callers share one attempt, and
    /// one that comes late gets the replacement. When it fails the dead client stays, so the next use tries again.
    /// </summary>
    public Task<T> ReopenAsync(T? dead)
    {
        if (_open is null) throw NodeUtils.ClientNotInit;
        Attempt attempt;
        lock (_lock)
        {
            if (_attempt is not null) return _attempt.Result;
            if (_client is not null && !ReferenceEquals(_client, dead)) return Task.FromResult(_client);
            attempt = _attempt = new();
        }
        _ = RunAsync(attempt);
        return attempt.Result;
    }

    /// <summary>Opens outside the lock, so neither status calls nor other callers wait for it. Ends in the attempt's result, never in an exception.</summary>
    private async Task RunAsync(Attempt attempt)
    {
        try
        {
            var client = await _open!(attempt.Dropped).ConfigureAwait(false);
            if (Install(attempt, client, out var replaced)) attempt.Succeed(client);
            if (replaced is not null) CloseClient(replaced);
        }
        catch (Exception e) { Fail(attempt, e); }
    }

    /// <summary>Makes the client current and hands back the one it replaces. For a dropped attempt that is the client itself.</summary>
    private bool Install(Attempt attempt, T client, out T? replaced)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_attempt, attempt)) { replaced = client; return false; }
            (replaced, _client, _attempt, _failure) = (_client, client, null, null);
            if (_holder is not null) _holder.Value = client;
            RegisterLocked();
            SetStatusLocked(new(NodeStatus.Connected));
            return true;
        }
    }

    private void Fail(Attempt attempt, Exception e)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
                if (_client is null)
                {
                    (_failure, _failureTime) = (e, Environment.TickCount64);
                    SetStatusLocked(new(NodeStatus.Reconnecting, e.Message));
                }
            }
        }
        attempt.Fail(e);
    }

    private async ValueTask<T> BorrowAsync(HashSet<string>? visited)
    {
        if (visited is not null && !visited.Add(InstanceId)) throw new RuleGoException($"circular ref:// reference: {InstanceId}");
        if (_chain is not null && await FromChainAsync(_chain, visited).ConfigureAwait(false) is { } own) return own;
        return await FromPoolAsync().ConfigureAwait(false);
    }

    /// <summary>A resource the chain has registered, initializing the chain node that owns it first if need be.</summary>
    private async ValueTask<T?> FromChainAsync(IChainCtx chain, HashSet<string>? visited)
    {
        if (chain.Resources.TryLookup(InstanceId, out var inst)) return await UnpackAsync(inst!, visited).ConfigureAwait(false);
        if (chain.GetNodeById(new(InstanceId)) is not ISharedNodeCtx target) return null;
        await InitOwnerAsync(target).ConfigureAwait(false);
        return chain.Resources.TryLookup(InstanceId, out inst) ? await UnpackAsync(inst!, visited).ConfigureAwait(false) : null;
    }

    /// <summary>An owning node registers its resource when initialized; a node that only borrows has nothing to register.</summary>
    private async ValueTask InitOwnerAsync(ISharedNodeCtx target)
    {
        if (target.GetNode() is not { } node || node is IBorrower { IsBorrower: true }) return;
        try { await target.GetInstanceAsync().ConfigureAwait(false); }
        catch (Exception e) { throw Errors.Wrap($"chain node {InstanceId} init", e); }
    }

    private async ValueTask<T> FromPoolAsync()
    {
        if (RuleConfig.NodePool is null) throw NodeUtils.NodePoolNil;
        var p = await RuleConfig.NodePool.GetInstanceAsync(InstanceId).ConfigureAwait(false);
        return p as T ?? throw new RuleGoException($"node pool resource {InstanceId} type {p?.GetType().Name} is incompatible");
    }

    private async ValueTask<T> UnpackAsync(object inst, HashSet<string>? visited)
    {
        if (inst is ConnHolder<T> h) return h.Value ?? throw new RuleGoException($"chain resource {InstanceId} connection is nil");
        object? raw;
        if (inst is IRefResolver r)
        {
            visited ??= [];
            visited.Add(InstanceId);
            raw = await r.ResolveRefChainAsync(visited).ConfigureAwait(false);
        }
        else if (inst is ISharedNode s) raw = await s.GetInstanceAsync().ConfigureAwait(false);
        else throw new RuleGoException($"chain resource {InstanceId} type {inst.GetType().Name} is incompatible");
        return raw switch
        {
            T t => t,
            null => throw new RuleGoException($"chain resource {InstanceId} connection is nil"),
            _ => throw new RuleGoException($"chain resource {InstanceId} resolved to {raw.GetType().Name}, incompatible with {NodeType}"),
        };
    }

    /// <summary>Closes the client. Callers waiting for one being opened fail at once, and it is closed should it still open.</summary>
    public void Close()
    {
        if (IsBorrower) return;
        Attempt? dropped;
        lock (_lock)
        {
            (dropped, _attempt) = (_attempt, null);
            CloseLocked();
        }
        dropped?.Fail(new RuleGoException($"{NodeType} client was closed while connecting"));
        dropped?.Cancel();
    }

    /// <summary>Closes <paramref name="dead"/> unless another client has replaced it already. True when it was the current one.</summary>
    public bool Discard(T dead)
    {
        if (IsBorrower) return false;
        lock (_lock)
        {
            if (!ReferenceEquals(_client, dead)) return false;
            CloseLocked();
            return true;
        }
    }

    private void CloseLocked()
    {
        var client = _client;
        if (_registered && _chain is not null && _holder is not null)
        {
            if (_chain.ResourceRegistry.TryLookup(_nodeId, out var cur) && ReferenceEquals(cur, _holder)) _chain.ResourceRegistry.Unregister(_nodeId);
            _registered = false;
        }
        (_client, _holder, _failure) = (null, null, null);
        SetStatusLocked(new(NodeStatus.Disconnected));
        if (client is not null) CloseClient(client);
    }

    private void CloseClient(T client)
    {
        if (_close is not null) _close(client);
        else (client as IDisposable)?.Dispose();
    }

    private void SetStatusLocked(StatusInfo s) { _status = s; _holder?.SetStatus(s); }
    public void SetStatus(NodeStatus status, string message = "") { lock (_lock) SetStatusLocked(new(status, message)); }

    /// <summary>Reports <paramref name="client"/> as lost, unless another has replaced it already.</summary>
    public void MarkLost(T client) { lock (_lock) if (ReferenceEquals(_client, client)) SetStatusLocked(new(NodeStatus.Reconnecting, "connection lost")); }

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

    public static (int Sent, int Failed) SendToRefTarget(IRuleContext ctx, INodePool? pool, string id, string target, byte[] data) =>
        Send(Resolve(ctx, pool, id), id, target, data);

    /// <summary>As <see cref="SendToRefTarget"/>, without blocking while a pooled client is being opened.</summary>
    public static async Task<(int Sent, int Failed)> SendToRefTargetAsync(IRuleContext ctx, INodePool? pool, string id, string target, byte[] data) =>
        Send(await ResolveAsync(ctx, pool, id).ConfigureAwait(false), id, target, data);

    private static async ValueTask<object?> ResolveAsync(IRuleContext ctx, INodePool? pool, string id)
    {
        if (Resolve(ctx, null, id) is { } own) return own;
        if (pool is null) return null;
        // As TryLookup of the pool: one that cannot be opened counts as not found.
        try { return await pool.GetInstanceAsync(id).ConfigureAwait(false); }
        catch (Exception) { return null; }
    }

    private static (int Sent, int Failed) Send(object? inst, string id, string target, byte[] data) => inst switch
    {
        null => throw new RuleGoException($"{ResourceNotFound.Message}: ref://{id}", ResourceNotFound),
        ITargetSender s => s.SendToTarget(target, data),
        _ => throw new RuleGoException($"{NotTargetSender.Message}: ref://{id} type {inst.GetType().Name}", NotTargetSender),
    };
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
