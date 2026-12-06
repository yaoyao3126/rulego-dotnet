namespace RuleGo.Utils;

public sealed class MemoryCache : ICache, IDisposable
{
    private sealed class Item { public object? Value; public long Expiration; public long LastAccess; }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Item> _items = [];
    private readonly TimeSpan _gcInterval;
    private readonly int _maxItems;
    private Timer? _gc;
    private long _clock;

    public static MemoryCache Default { get; } = new(TimeSpan.FromMinutes(5), 100_000);

    public MemoryCache(TimeSpan gcInterval = default, int maxItems = 0)
    {
        _gcInterval = gcInterval > TimeSpan.Zero ? gcInterval : TimeSpan.FromMinutes(5);
        _maxItems = maxItems;
    }

    internal bool GcRunning { get { lock (_lock) return _gc is not null; } }
    internal int Count { get { lock (_lock) return _items.Count; } }

    private static long Now => System.Diagnostics.Stopwatch.GetTimestamp();

    public void Set(string key, object? value, string ttl = "")
    {
        var dur = string.IsNullOrEmpty(ttl) ? TimeSpan.Zero : GoTime.ParseDuration(ttl);
        lock (_lock)
        {
            var expiration = dur > TimeSpan.Zero ? Now + (long)(dur.TotalSeconds * System.Diagnostics.Stopwatch.Frequency) : 0;
            _items[key] = new Item { Value = value, Expiration = expiration, LastAccess = ++_clock };
            while (_maxItems > 0 && _items.Count > _maxItems) EvictOldest(key);
            if (expiration > 0 && _gc is null) StartGcLocked();
        }
    }

    private void EvictOldest(string skip)
    {
        string? oldest = null;
        var min = long.MaxValue;
        foreach (var (k, it) in _items)
            if (k != skip && it.LastAccess < min) (oldest, min) = (k, it.LastAccess);
        if (oldest is not null) _items.Remove(oldest);
    }

    private static bool Alive(Item it) => it.Expiration == 0 || Now <= it.Expiration;

    public object? Get(string key)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(key, out var it) || !Alive(it)) throw Errors.CacheMiss;
            it.LastAccess = ++_clock;
            return it.Value;
        }
    }

    public bool Has(string key) { lock (_lock) return _items.TryGetValue(key, out var it) && Alive(it); }
    public void Delete(string key) { lock (_lock) _items.Remove(key); }

    public void DeleteByPrefix(string prefix)
    {
        lock (_lock)
            foreach (var k in _items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _items.Remove(k);
    }

    public Dict GetByPrefix(string prefix)
    {
        lock (_lock)
            return _items.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal) && Alive(p.Value)).ToDictionary(p => p.Key, p => p.Value.Value);
    }

    public void StartGc()
    {
        lock (_lock)
            if (_gc is null && _items.Values.Any(i => i.Expiration > 0)) StartGcLocked();
    }

    private void StartGcLocked() => _gc = new Timer(static s => ((MemoryCache)s!).DeleteExpired(), this, _gcInterval, _gcInterval);

    public void StopGc() { lock (_lock) { _gc?.Dispose(); _gc = null; } }

    private void DeleteExpired()
    {
        lock (_lock)
        {
            foreach (var k in _items.Where(p => !Alive(p.Value)).Select(p => p.Key).ToList()) _items.Remove(k);
            if (!_items.Values.Any(i => i.Expiration > 0)) { _gc?.Dispose(); _gc = null; }
        }
    }

    public void Dispose() => StopGc();
}

/// <summary>Prefixes every key, isolating one rule chain's entries inside a shared cache.</summary>
public sealed class NamespaceCache(ICache? cache, string ns) : ICache
{
    private ICache Inner => cache ?? throw Errors.CacheNotInitialized;
    public string Namespace => ns;
    public void Set(string key, object? value, string ttl = "") => Inner.Set(ns + key, value, ttl);
    public object? Get(string key) => Inner.Get(ns + key);
    public bool Has(string key) => cache?.Has(ns + key) ?? false;
    public void Delete(string key) => Inner.Delete(ns + key);
    public void DeleteByPrefix(string prefix) => Inner.DeleteByPrefix(ns + prefix);
    public Dict GetByPrefix(string prefix) =>
        cache is null ? [] : cache.GetByPrefix(ns + prefix).Where(p => p.Key.Length > ns.Length).ToDictionary(p => p.Key[ns.Length..], p => p.Value);
}
