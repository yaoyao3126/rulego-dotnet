using System.Text.RegularExpressions;
namespace RuleGo.Endpoints;

public interface ISender { void Send(byte[] data); }

/// <summary>A live client connection that components can push to by key.</summary>
public sealed class Session
{
    private readonly Lock _lock = new();
    private string _key;
    private bool _resolved;
    private long _lastSeen;
    public ISender Sender { get; }
    public Session(string key, ISender sender) { (_key, Sender) = (key, sender); Touch(); }
    public void Touch() => TouchAt(DateTime.UtcNow);
    public void TouchAt(DateTime t) => Interlocked.Exchange(ref _lastSeen, t.Ticks);
    public DateTime LastSeen => new(Interlocked.Read(ref _lastSeen), DateTimeKind.Utc);
    public string Key { get { lock (_lock) return _key; } }
    public bool IsResolved { get { lock (_lock) return _resolved; } }
    public void SetKey(string key) { if (key.Length == 0) return; lock (_lock) (_key, _resolved) = (key, true); }
}

public sealed class SessionRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly Lock _lock = new();
    private CancellationTokenSource? _sweep;
    private Task _sweepTask = Task.CompletedTask;

    public int Count => _sessions.Count;
    public void Add(Session? s) { if (s is not null) _sessions[s.Key] = s; }
    public void Remove(string key) => _sessions.TryRemove(key, out _);
    public void Clear() => _sessions.Clear();

    public void Rekey(Session? s, string newKey)
    {
        if (s is null || newKey.Length == 0) return;
        var old = s.Key;
        s.SetKey(newKey);
        if (old != newKey) _sessions.TryRemove(old, out _);
        _sessions[newKey] = s;
    }

    /// <summary>Empty or "*" selects every session.</summary>
    public List<Session> Lookup(string target) => [.. _sessions.Values.Where(s => target is "" or "*" || s.Key == target)];

    /// <summary>Pushes to every matching session; a failing session does not stop the others.</summary>
    public (int Sent, int Failed) Send(string target, byte[] data)
    {
        int sent = 0, failed = 0;
        foreach (var s in Lookup(target))
        {
            try { s.Sender.Send(data); sent++; } catch (Exception) { failed++; }
        }
        return (sent, failed);
    }

    public void StartSweeping(TimeSpan ttl, TimeSpan interval)
    {
        if (ttl <= TimeSpan.Zero || interval <= TimeSpan.Zero) return;
        lock (_lock)
        {
            if (_sweep is not null) return;
            var cts = _sweep = new();
            _sweepTask = Task.Run(async () =>
            {
                using var owned = cts; // only StopSweeping ends the loop, after clearing _sweep under the lock
                using var timer = new PeriodicTimer(interval);
                try { while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false)) Sweep(DateTime.UtcNow, ttl); }
                catch (OperationCanceledException) { }
            });
        }
    }

    public void StopSweeping()
    {
        Task t;
        lock (_lock) { _sweep?.Cancel(); _sweep = null; t = _sweepTask; }
        t.GetAwaiter().GetResult();
    }

    /// <summary>Stops sweeping; the registered sessions stay. Calling it again is harmless.</summary>
    public void Dispose() => StopSweeping();

    internal int Sweep(DateTime now, TimeSpan ttl)
    {
        var deadline = now - ttl;
        var evicted = 0;
        foreach (var (k, s) in _sessions)
        {
            if (s.LastSeen > deadline || !_sessions.TryRemove(KeyValuePair.Create(k, s))) continue;
            if (s.LastSeen > deadline) { _sessions[k] = s; continue; }
            if (s.Key != k) continue;
            (s.Sender as IDisposable)?.Dispose();
            evicted++;
        }
        return evicted;
    }
}

/// <summary>Derives a session key from the first frame using one or more templates; the first non-empty result wins.</summary>
public sealed class SessionKeyResolver
{
    private static readonly ConcurrentDictionary<string, Regex?> Cache = new();
    private readonly List<Template> _templates = [];

    public SessionKeyResolver(object? cfg)
    {
        IEnumerable<string> sources = cfg switch
        {
            string { Length: > 0 } s => [s],
            IEnumerable<string> l => l,
            IEnumerable<object?> l => l.OfType<string>(),
            _ => [],
        };
        foreach (var s in sources) { try { _templates.Add(Template.Create(s)); } catch (RuleGoException) { } }
    }

    public string Resolve(RuleMsg msg, byte[] data)
    {
        if (_templates.Count == 0) return "";
        var env = Env(msg, data);
        return _templates.Select(t => t.ExecuteAsString(env)).FirstOrDefault(s => s.Length > 0) ?? "";
    }

    private static Dict Env(RuleMsg msg, byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        var md = msg.Metadata.Values();
        var env = new Dict { ["id"] = msg.Id, ["ts"] = msg.Ts, ["msgType"] = msg.Type, ["dataType"] = msg.DataType, ["data"] = text };
        if (text.Length > 0 && GoJson.TryParse(text, out var json)) env["msg"] = json;
        else { try { env["msg"] = msg.GetJsonData(); } catch (RuleGoException) { env["msg"] = msg.GetData(); } }
        foreach (var (k, v) in md) env[k] = v;
        env["metadata"] = md;
        env["hex"] = (Func<string, string>)(s => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(s)));
        env["reFind"] = (Func<string, string, string>)Find;
        return env;
    }

    private static string Find(string pattern, string s)
    {
        var re = Cache.GetOrAdd(pattern, static p => { try { return new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); } catch (ArgumentException) { return null; } });
        var m = re?.Match(s);
        return m is not { Success: true } ? "" : m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
    }
}
