using System.Security.Cryptography;
namespace RuleGo.Types;

/// <summary>Distributed lock abstraction. Tokens guard against releasing another holder's lock.</summary>
public interface ILocker
{
    Task<string> LockAsync(Context ctx, string key, TimeSpan expiration);
    Task UnlockAsync(Context ctx, string key, string token);
    /// <summary>Returns the token, or null when the lock is held by someone else.</summary>
    Task<string?> TryLockAsync(Context ctx, string key, TimeSpan expiration);
    Task<string> LockWithRetryAsync(Context ctx, string key, TimeSpan expiration, TimeSpan retryInterval, int maxRetries);
}

public interface ILeaseRenewer { Task<bool> RenewAsync(Context ctx, string key, string token, TimeSpan expiration); }

public sealed class LocalLocker : ILocker, ILeaseRenewer
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(50);
    internal static TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Token, DateTime ExpireAt)> _locks = [];
    private DateTime _lastSweep;

    internal int Count { get { lock (_lock) return _locks.Count; } }

    public async Task<string> LockAsync(Context ctx, string key, TimeSpan expiration)
    {
        while (true)
        {
            if (TryLock(key, expiration) is { } token) return token;
            await Delay(ctx, RetryInterval).ConfigureAwait(false);
        }
    }

    private static async Task Delay(Context ctx, TimeSpan d)
    {
        try { await Task.Delay(d, ctx.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw ctx.Err ?? Errors.ContextCanceled; }
    }

    public Task UnlockAsync(Context ctx, string key, string token)
    {
        lock (_lock)
        {
            if (!_locks.TryGetValue(key, out var e) || e.Token != token) return Task.FromException(Errors.LockNotHeld);
            _locks.Remove(key);
            return Task.CompletedTask;
        }
    }

    public Task<string?> TryLockAsync(Context ctx, string key, TimeSpan expiration) => Task.FromResult(TryLock(key, expiration));

    public Task<bool> RenewAsync(Context ctx, string key, string token, TimeSpan expiration)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (!_locks.TryGetValue(key, out var e) || e.Token != token || now >= e.ExpireAt) return Task.FromResult(false);
            _locks[key] = (token, now + expiration);
            return Task.FromResult(true);
        }
    }

    public async Task<string> LockWithRetryAsync(Context ctx, string key, TimeSpan expiration, TimeSpan retryInterval, int maxRetries)
    {
        if (retryInterval <= TimeSpan.Zero) retryInterval = RetryInterval;
        for (var i = 0; i <= maxRetries; i++)
        {
            if (TryLock(key, expiration) is { } token) return token;
            if (i < maxRetries) await Delay(ctx, retryInterval).ConfigureAwait(false);
        }
        throw new RuleGoException($"rulego: lock {key} not acquired after {maxRetries} retries");
    }

    private string? TryLock(string key, TimeSpan expiration)
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (now - _lastSweep >= SweepInterval)
            {
                foreach (var k in _locks.Where(p => now > p.Value.ExpireAt).Select(p => p.Key).ToList()) _locks.Remove(k);
                _lastSweep = now;
            }
            if (_locks.TryGetValue(key, out var e) && now < e.ExpireAt) return null;
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _locks[key] = (token, now + expiration);
            return token;
        }
    }
}

/// <summary>Runs an action at most once across instances sharing a locker. Without a locker everything is allowed.</summary>
public sealed class OnceGuard(Config config, string scope, TimeSpan? ttl = null, bool failOpen = false)
{
    private readonly TimeSpan _ttl = ttl is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromHours(1);

    public static string Scope(string component, params string[] segments) =>
        string.Join(':', [component, .. segments.Where(s => s.Length > 0)]);

    public async Task<bool> AllowAsync(Context? ctx, string key)
    {
        if (config.Locker is null) return true;
        try
        {
            if (await config.Locker.TryLockAsync(ctx ?? Context.Background, $"rulego:once:{scope}:{key}", _ttl).ConfigureAwait(false) is null)
            {
                config.Logger?.Info($"once guard {scope} key={key} already executed by another holder, skip");
                return false;
            }
            config.Logger?.Debug($"once guard {scope} key={key} acquired");
            return true;
        }
        catch (Exception e)
        {
            config.Logger?.Warn($"once guard {scope} key={key} backend error, {(failOpen ? "fail-open proceed" : "skip action")}: {e.Message}");
            return failOpen;
        }
    }
}

/// <summary>Leader election over a lease: exactly one holder is active at a time.</summary>
public sealed class ActiveGuard
{
    private readonly ILocker? _locker;
    private readonly ILogger? _logger;
    private readonly string _key;
    private readonly Lock _lock = new();
    private bool _active;
    private string _token = "";

    public TimeSpan Ttl { get; }
    public TimeSpan Interval { get; }

    public ActiveGuard(Config config, string scope, TimeSpan? ttl = null, TimeSpan? interval = null)
    {
        _locker = config.Locker;
        _logger = config.Logger;
        _key = "rulego:active:" + scope;
        Ttl = ttl is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(15);
        Interval = interval is { } i && i > TimeSpan.Zero && i < Ttl / 3 ? i : Ttl / 3;
    }

    public bool IsActive { get { if (_locker is null) return true; lock (_lock) return _active; } }

    public async Task RunAsync(Context ctx, Func<Task> onPromoted, Action? onDemoted)
    {
        if (_locker is null)
        {
            try { await onPromoted().ConfigureAwait(false); }
            catch (Exception e) { _logger?.Warn($"active guard {_key} activate: {e.Message}"); }
            await Wait(ctx, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            return;
        }
        while (!ctx.IsDone)
        {
            await Tick(ctx, onPromoted, onDemoted).ConfigureAwait(false);
            await Wait(ctx, Interval).ConfigureAwait(false);
        }
        var token = Clear();
        onDemoted?.Invoke();
        if (token.Length > 0) await Release(token).ConfigureAwait(false);
    }

    private static Task Wait(Context ctx, TimeSpan d) =>
        Task.Delay(d, ctx.Token).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private string Clear()
    {
        lock (_lock) { var t = _token; (_active, _token) = (false, ""); return t; }
    }

    public async Task DemoteAsync(Action? onDemoted)
    {
        if (_locker is null) return;
        string token;
        lock (_lock)
        {
            if (!_active) return;
            token = _token;
            (_active, _token) = (false, "");
        }
        if (token.Length > 0) await Release(token).ConfigureAwait(false);
        _logger?.Warn($"active guard {_key} demoted by consumer");
        onDemoted?.Invoke();
    }

    private async Task Tick(Context ctx, Func<Task> onPromoted, Action? onDemoted)
    {
        bool active; string token;
        lock (_lock) (active, token) = (_active, _token);
        if (active)
        {
            if (await Renew(ctx, token).ConfigureAwait(false)) return;
            Clear();
            _logger?.Warn($"active guard {_key} lost lease, demote");
            onDemoted?.Invoke();
            return;
        }
        string? acquired;
        try { acquired = await _locker!.TryLockAsync(ctx, _key, Ttl).ConfigureAwait(false); }
        catch (Exception e) { _logger?.Warn($"active guard {_key} try lock: {e.Message}"); return; }
        if (acquired is null) return;
        lock (_lock) (_active, _token) = (true, acquired);
        try { await onPromoted().ConfigureAwait(false); }
        catch (Exception e)
        {
            _logger?.Warn($"active guard {_key} activate: {e.Message}");
            Clear();
            onDemoted?.Invoke();
            await Release(acquired).ConfigureAwait(false);
            return;
        }
        _logger?.Info($"active guard {_key} acquired");
    }

    private async Task<bool> Renew(Context ctx, string token)
    {
        try
        {
            if (_locker is ILeaseRenewer r) return await r.RenewAsync(ctx, _key, token, Ttl).ConfigureAwait(false);
            await _locker!.UnlockAsync(ctx, _key, token).ConfigureAwait(false);
            if (await _locker.TryLockAsync(ctx, _key, Ttl).ConfigureAwait(false) is not { } t) return false;
            lock (_lock) _token = t;
            return true;
        }
        catch (Exception e) { _logger?.Warn($"active guard {_key} renew: {e.Message}"); return false; }
    }

    private async Task Release(string token)
    {
        using var h = Context.Background.WithTimeout(TimeSpan.FromSeconds(3));
        try { await _locker!.UnlockAsync(h.Context, _key, token).ConfigureAwait(false); } catch (Exception) { }
    }
}
