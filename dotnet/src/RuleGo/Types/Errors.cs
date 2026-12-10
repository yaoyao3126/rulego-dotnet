namespace RuleGo.Types;

/// <summary>Base type for engine errors. Errors travel through the engine as values, like Go errors.</summary>
public class RuleGoException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Sentinel errors. Compare with <see cref="Errors.Is"/>, which walks wrapped errors.</summary>
public static class Errors
{
    public static readonly RuleGoException ConcurrencyLimitReached = new("concurrency limit reached");
    public static readonly RuleGoException CacheNotInitialized = new("cache not initialized");
    public static readonly RuleGoException CacheMiss = new("cache: key is missing");
    public static readonly RuleGoException EngineShuttingDown = new("engine is shutting down");
    public static readonly RuleGoException EngineNotInitialized = new("rule engine not initialized");
    public static readonly RuleGoException EngineReloadTimeout = new("engine reload timeout");
    public static readonly RuleGoException EngineReloadBackpressureLimit = new("engine reload backpressure limit reached - rejecting message to prevent memory overflow");
    public static readonly RuleGoException RuleChainHasNoNodes = new("the rule chain has no nodes");
    public static readonly RuleGoException EngineDisabled = new("the rule chain has been disabled");
    public static readonly RuleGoException EngineDslEmpty = new("dsl can not empty");
    public static readonly RuleGoException RuleChainNotFound = new("rule chain not found");
    public static readonly RuleGoException NodeNotFound = new("node not found");
    public static readonly RuleGoException MsgHopBudgetExceeded = new("message hop budget exceeded");
    public static readonly RuleGoException LockNotHeld = new("rulego: lock token mismatch");
    public static readonly RuleGoException LeaseRenewUnsupported = new("rulego: locker does not support lease renewal");
    public static readonly RuleGoException ContextCanceled = new("context canceled");
    public static readonly RuleGoException ContextDeadlineExceeded = new("context deadline exceeded");

    public static bool Is(Exception? err, Exception target)
    {
        for (var e = err; e is not null; e = e.InnerException)
            if (ReferenceEquals(e, target)) return true;
        return false;
    }

    /// <summary>Equivalent of fmt.Errorf("prefix: %w", err).</summary>
    public static RuleGoException Wrap(string prefix, Exception inner) => new($"{prefix}: {inner.Message}", inner);

    /// <summary>The exception itself when it is already a RuleGoException, else one carrying its message (and it as the cause).</summary>
    public static RuleGoException From(Exception e) => e as RuleGoException ?? new RuleGoException(e.Message, e);
}
