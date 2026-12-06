namespace RuleGo.Engine;

public sealed class RuleEnginePool : IRuleEnginePool
{
    private readonly ConcurrentDictionary<string, RuleEngine> _entries = new();
    private readonly ConcurrentDictionary<string, RuleEngine> _aliases = new();

    public static RuleEnginePool Default { get; } = new();
    public Callbacks Callbacks { get; set; } = new();
    public IEnumerable<KeyValuePair<string, IRuleEngine>> Entries => _entries.Select(p => KeyValuePair.Create(p.Key, (IRuleEngine)p.Value));

    /// <summary>Loads every *.json chain below a folder; files that fail to load are logged and skipped.</summary>
    public void Load(string folderPath, params RuleEngineOption[] opts)
    {
        if (!folderPath.EndsWith("*.json", StringComparison.OrdinalIgnoreCase))
            folderPath = folderPath.Length == 0 ? "./*.json" : folderPath is [.., '/' or '\\'] ? folderPath + "*.json" : folderPath + "/*.json";
        foreach (var path in Fs.GetFilePaths(folderPath))
        {
            if (Fs.Load(path) is not { } bytes) continue;
            try { New("", Encoding.UTF8.GetString(bytes), opts); }
            catch (Exception e) { StdLogger.Default.Warn($"Load rule chain error: {path}: {e.Message}"); }
        }
    }

    public IRuleEngine New(string id, string dsl, params RuleEngineOption[] opts)
    {
        if (_entries.TryGetValue(id, out var existing)) return existing;
        var engine = new RuleEngine(id, dsl, [.. opts, Options.WithRuleEnginePool(this)]);
        if (engine.Id.Length > 0 && !_entries.TryAdd(engine.Id, engine))
        {
            engine.StopAsync().GetAwaiter().GetResult();
            return _entries[engine.Id];
        }
        foreach (var alias in engine.Aliases) if (alias != engine.Id) _aliases[alias] = engine;
        if (Callbacks.OnUpdated is { } updated) engine.OnUpdated = updated;
        Callbacks.OnNew?.Invoke(engine.Id, dsl);
        return engine;
    }

    public IRuleEngine? Get(string id) => _entries.GetValueOrDefault(id) ?? _aliases.GetValueOrDefault(id);

    public void Del(string id)
    {
        if (Get(id) is not RuleEngine engine) return;
        engine.StopAsync(Context.Background).GetAwaiter().GetResult();
        _entries.TryRemove(engine.Id, out _);
        foreach (var a in engine.Aliases) _aliases.TryRemove(KeyValuePair.Create(a, engine));
        Callbacks.OnDeleted?.Invoke(engine.Id);
    }

    public void Stop() { foreach (var id in _entries.Keys) Del(id); }
    public void OnMsg(RuleMsg msg) { foreach (var e in _entries.Values) e.OnMsg(msg); }
    public void Reload(params RuleEngineOption[] opts)
    {
        foreach (var e in _entries.Values)
        {
            try { e.Reload(opts); }
            catch (Exception ex) { e.Config.Logger?.Error($"Reload rule chain {e.Id} error: {ex.Message}"); }
        }
    }
}
