namespace RuleGo.Engine;

/// <summary>Shutdown and reload bookkeeping: counts in-flight operations and lets callers await quiescence.</summary>
/// <param name="timeout">How long <see cref="GracefulStopAsync(Action?)"/> waits for active work; zero or less means <see cref="DefaultShutdownTimeout"/>.</param>
public sealed class GracefulShutdown(TimeSpan timeout = default)
{
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(10);
    private readonly CancelHandle _handle = Context.Background.WithCancel();
    public TimeSpan ShutdownTimeout { get; } = timeout > TimeSpan.Zero ? timeout : DefaultShutdownTimeout;
    private int _shuttingDown, _reloading;
    private long _active;

    public Context ShutdownContext => _handle.Context;
    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1;
    public long ActiveOperations => Interlocked.Read(ref _active);
    public long Increment() => Interlocked.Increment(ref _active);
    public long Decrement() => Interlocked.Decrement(ref _active);
    /// <summary>Returns true for the single caller that starts the shutdown.</summary>
    public bool BeginShutdown() => Interlocked.CompareExchange(ref _shuttingDown, 1, 0) == 0;
    public void ForceStop() => _handle.Cancel();

    /// <summary>
    /// Two-phase stop: refuse new work and let running operations finish for up to <paramref name="timeout"/>,
    /// then cancel <see cref="ShutdownContext"/> and run <paramref name="stop"/>. Only the first call does anything.
    /// </summary>
    public async Task GracefulStopAsync(Action? stop, TimeSpan timeout)
    {
        if (!BeginShutdown()) return;
        await WaitForActiveOperationsAsync(timeout).ConfigureAwait(false);
        ForceStop();
        stop?.Invoke();
    }

    /// <summary>Two-phase stop with the configured <see cref="ShutdownTimeout"/>.</summary>
    public Task GracefulStopAsync(Action? stop) => GracefulStopAsync(stop, ShutdownTimeout);

    /// <summary>Go's CheckShutdownContext: fails once <paramref name="ctx"/> is done; a null context never fails.</summary>
    public static void CheckShutdownContext(Context? ctx)
    {
        if (ctx is { IsDone: true }) throw new RuleGoException($"operation cancelled: {ctx.Err?.Message}");
    }

    public bool IsReloading { get => Volatile.Read(ref _reloading) == 1; set => Volatile.Write(ref _reloading, value ? 1 : 0); }

    public void CheckShutdownSignal()
    {
        if (IsShuttingDown || ShutdownContext.IsDone) throw new RuleGoException("operation cancelled due to shutdown");
    }

    public Task<bool> WaitForActiveOperationsAsync(TimeSpan timeout) => Poll(() => ActiveOperations <= 0, timeout);
    public Task<bool> WaitForReloadCompleteAsync(TimeSpan timeout) => Poll(() => !IsReloading, timeout);

    private static async Task<bool> Poll(Func<bool> done, TimeSpan timeout)
    {
        // Stopwatch, not Environment.TickCount64: the coarse tick count can end the wait a few ms before the timeout.
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!done())
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start) >= timeout) return false;
            await Task.Delay(10).ConfigureAwait(false);
        }
        return true;
    }
}
