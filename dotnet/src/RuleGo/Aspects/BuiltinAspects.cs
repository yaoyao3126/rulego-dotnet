namespace RuleGo.Aspects;

public sealed class DebugAspect : IBeforeAspect, IAfterAspect
{
    public int Order => 900;
    public IAspect New() => new DebugAspect();
    public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
    public RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType) { Emit(ctx, FlowTypes.In, msg, relationType, null); return msg; }
    public RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType) { Emit(ctx, FlowTypes.Out, msg, relationType, err); return msg; }
    private static void Emit(IRuleContext ctx, string flow, RuleMsg msg, string relation, Exception? err) =>
        ctx.OnDebug(ctx.RuleChain?.GetNodeId().Id ?? "", flow, ctx.GetSelfId(), msg, relation, err);
}

/// <summary>Rejects messages beyond a concurrency limit.</summary>
public sealed class ConcurrencyLimiterAspect(long max) : IStartAspect, ICompletedAspect
{
    private long _current;
    public int Order => 10;
    public IAspect New() => new ConcurrencyLimiterAspect(max);
    public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;

    public RuleMsg Start(IRuleContext ctx, RuleMsg msg)
    {
        if (Interlocked.Increment(ref _current) <= max) return msg;
        Interlocked.Decrement(ref _current);
        throw Errors.ConcurrencyLimitReached;
    }

    public RuleMsg Completed(IRuleContext ctx, RuleMsg msg) { Interlocked.Decrement(ref _current); return msg; }
}

public sealed class MetricsAspect(EngineMetrics? metrics = null) : IStartAspect, IEndAspect, ICompletedAspect
{
    private readonly EngineMetrics? _shared = metrics;
    public EngineMetrics Metrics { get; } = metrics ?? new();
    public int Order => 20;

    /// <summary>Explicitly supplied metrics are shared with the engine; otherwise each engine gets its own.</summary>
    public IAspect New() { _shared?.Reset(); return new MetricsAspect(_shared); }
    public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
    public RuleMsg Start(IRuleContext ctx, RuleMsg msg) { Metrics.IncrementCurrent(); Metrics.IncrementTotal(); return msg; }
    public RuleMsg End(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType)
    {
        if (err is null) Metrics.IncrementSuccess(); else Metrics.IncrementFailed();
        return msg;
    }
    public RuleMsg Completed(IRuleContext ctx, RuleMsg msg) { Metrics.DecrementCurrent(); return msg; }
}

/// <summary>Skips a node that keeps failing, until a cool-down has passed.</summary>
public sealed class SkipFallbackAspect : IAroundAspect, IAfterAspect, IOnReloadAspect, IOnDestroyAspect
{
    public static readonly RuleGoException FallbackError = new("skip fallback error");
    private sealed class NodeError { public long Count, LastTime; }
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, NodeError>> _errors = new();

    public long ErrorCountLimit { get; init; } = 3;
    public TimeSpan LimitDuration { get; init; } = TimeSpan.FromSeconds(10);
    public Func<IRuleContext, RuleMsg, string, bool>? PointCutFunc { get; init; }
    public int Order => 10;
    public IAspect New() => new SkipFallbackAspect
    {
        ErrorCountLimit = ErrorCountLimit == 0 ? 3 : ErrorCountLimit,
        LimitDuration = LimitDuration == TimeSpan.Zero ? TimeSpan.FromSeconds(10) : LimitDuration,
    };
    public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => PointCutFunc?.Invoke(ctx, msg, relationType) ?? true;

    public async ValueTask<(RuleMsg Msg, bool Proceed)> AroundAsync(IRuleContext ctx, RuleMsg msg, string relationType)
    {
        if (_errors.TryGetValue(ctx.RuleChain!.GetNodeId().Id, out var nodes) && nodes.TryGetValue(ctx.GetSelfId(), out var e) && Interlocked.Read(ref e.Count) >= ErrorCountLimit)
        {
            if (Interlocked.Read(ref e.LastTime) + (long)LimitDuration.TotalMilliseconds < Environment.TickCount64) nodes.TryRemove(ctx.GetSelfId(), out _);
            else
            {
                await ctx.TellFailure(msg, FallbackError).ConfigureAwait(false);
                return (msg, false);
            }
        }
        return (msg, true);
    }

    public RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType)
    {
        if (relationType != RelationTypes.Failure) return msg;
        var e = _errors.GetOrAdd(ctx.RuleChain!.GetNodeId().Id, _ => new()).GetOrAdd(ctx.GetSelfId(), _ => new());
        Interlocked.Increment(ref e.Count);
        Interlocked.Exchange(ref e.LastTime, Environment.TickCount64);
        return msg;
    }

    public void OnReload(INodeCtx parentCtx, INodeCtx ctx)
    {
        var id = ctx.GetNodeId();
        if (id.Type == ComponentType.Chain) _errors.TryRemove(id.Id, out _);
        else if (_errors.TryGetValue(parentCtx.GetNodeId().Id, out var nodes)) nodes.TryRemove(id.Id, out _);
    }

    public void OnDestroy(INodeCtx chainCtx) { if (chainCtx.GetNodeId() is { Type: ComponentType.Chain } id) _errors.TryRemove(id.Id, out _); }
}

public sealed class ValidatorAspect : IOnChainBeforeInitAspect
{
    public int Order => 10;
    public IAspect New() => new ValidatorAspect();
    public void OnChainBeforeInit(Config config, RuleChain def) { foreach (var r in ValidationRules.Default.Rules) r(config, def); }
}

/// <summary>Chain validation rules; a rule throws to reject a definition.</summary>
public sealed class ValidationRules
{
    public static readonly RuleGoException NotAllowEndpointNode = new("the sub rule chain does not allow endpoint nodes");
    public static readonly RuleGoException CycleDetected = new("cycle detected in rule chain");
    public static ValidationRules Default { get; } = new();

    private readonly Lock _lock = new();
    private readonly List<Action<Config, RuleChain>> _rules =
    [
        (_, def) => { if (!def.Info.Root && def.Metadata.Endpoints is { Count: > 0 }) throw NotAllowEndpointNode; },
        (config, def) => { if (!config.AllowCycle) CheckCycles(def.Metadata); },
    ];

    public void AddRule(params Action<Config, RuleChain>[] rules) { lock (_lock) _rules.AddRange(rules); }
    public Action<Config, RuleChain>[] Rules { get { lock (_lock) return [.. _rules]; } }

    public static void CheckCycles(RuleMetadata metadata)
    {
        var nodes = metadata.Nodes ?? [];
        var adj = nodes.Select(n => n.Id).Distinct().ToDictionary(id => id, _ => new List<string>());
        var degree = adj.Keys.ToDictionary(id => id, _ => 0);
        foreach (var c in metadata.Connections ?? [])
            if (adj.TryGetValue(c.FromId, out var l) && adj.ContainsKey(c.ToId)) { l.Add(c.ToId); degree[c.ToId]++; }
        if (Sortable(adj, degree) < nodes.Count) throw CycleDetected;
    }

    /// <summary>Kahn's algorithm: how many nodes can be ordered; any left over sit on a cycle (or are duplicate ids).</summary>
    private static int Sortable(Dictionary<string, List<string>> adj, Dictionary<string, int> degree)
    {
        var queue = new Queue<string>(degree.Where(p => p.Value == 0).Select(p => p.Key));
        var processed = 0;
        while (queue.TryDequeue(out var n))
        {
            processed++;
            foreach (var next in adj[n]) if (--degree[next] == 0) queue.Enqueue(next);
        }
        return processed;
    }
}
