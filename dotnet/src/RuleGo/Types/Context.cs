namespace RuleGo.Types;

/// <summary>
/// Request-scoped cancellation, deadline and values. A <see cref="CancellationToken"/> alone cannot carry
/// values or report why it ended, and both are visible to components.
/// </summary>
public sealed class Context
{
    private readonly Context? _parent;
    private readonly object? _key;
    private readonly object? _value;
    private readonly Context? _valueFallback;
    private Exception? _err;

    public CancellationToken Token { get; private init; }
    public DateTimeOffset? Deadline { get; private init; }

    public static Context Background { get; } = new(null, null, null, null);

    private Context(Context? parent, object? key, object? value, Context? valueFallback)
        => (_parent, _key, _value, _valueFallback) = (parent, key, value, valueFallback);

    public bool IsDone => Token.IsCancellationRequested;

    public Exception? Err
    {
        get
        {
            if (!Token.IsCancellationRequested) return null;
            for (var c = this; c is not null; c = c._parent)
                if (Volatile.Read(ref c._err) is { } e) return e;
            return Errors.ContextCanceled;
        }
    }

    public object? Value(object key)
    {
        for (var c = this; c is not null; c = c._parent)
        {
            if (c._key is not null && c._key.Equals(key)) return c._value;
            if (c._valueFallback?.Value(key) is { } v) return v;
        }
        return null;
    }

    public Context WithValue(object key, object? value) =>
        new(this, key, value, null) { Token = Token, Deadline = Deadline };

    public static Context FromToken(CancellationToken token) => new(null, null, null, null) { Token = token };

    public CancelHandle WithCancel()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ctx = new Context(this, null, null, null) { Token = cts.Token, Deadline = Deadline };
        return new CancelHandle(ctx, cts);
    }

    public CancelHandle WithTimeout(TimeSpan timeout) => WithDeadline(DateTimeOffset.UtcNow + timeout);

    public CancelHandle WithDeadline(DateTimeOffset deadline)
    {
        if (Deadline is { } d && d < deadline) deadline = d;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ctx = new Context(this, null, null, null) { Token = cts.Token, Deadline = deadline };
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ctx.SetErr(Errors.ContextDeadlineExceeded);
            cts.Cancel();
            return new CancelHandle(ctx, cts);
        }
        var timer = new Timer(static s =>
        {
            var (c, src) = ((Context, CancellationTokenSource))s!;
            c.SetErr(Errors.ContextDeadlineExceeded);
            try { src.Cancel(); } catch (ObjectDisposedException) { }
        }, (ctx, cts), remaining, Timeout.InfiniteTimeSpan);
        return new CancelHandle(ctx, cts, timer);
    }

    /// <summary>Ends when either context ends; values resolve from this context first, then <paramref name="other"/>.</summary>
    public CancelHandle Combine(Context other)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Token, other.Token);
        var deadline = (Deadline, other.Deadline) switch
        {
            ({ } a, { } b) => a < b ? a : b,
            var (a, b) => a ?? b,
        };
        return new CancelHandle(new Context(this, null, null, other) { Token = cts.Token, Deadline = deadline }, cts);
    }

    internal void SetErr(Exception err)
    {
        if (!Token.IsCancellationRequested) Interlocked.CompareExchange(ref _err, err, null);
    }
}

/// <summary>Owns a derived context. Disposing cancels it, like Go's deferred cancel().</summary>
public sealed class CancelHandle(Context context, CancellationTokenSource cts, Timer? timer = null) : IDisposable
{
    public Context Context { get; } = context;

    public void Cancel()
    {
        timer?.Dispose();
        Context.SetErr(Errors.ContextCanceled);
        cts.Cancel();
    }

    public void Dispose() => Cancel();
}
