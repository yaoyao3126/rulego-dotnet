namespace RuleGo.Utils;

public sealed class FuncMap
{
    private readonly ConcurrentDictionary<string, object> _v = new();
    public void Register(string name, object value) => _v[name] = value;
    public void RegisterAll(IEnumerable<KeyValuePair<string, object>> values) { foreach (var (k, v) in values) _v[k] = v; }
    public void UnRegister(string name) => _v.TryRemove(name, out _);
    public object? Get(string name) => _v.GetValueOrDefault(name);
    public Dictionary<string, object> GetAll() => new(_v);
    public List<string> Names() => [.. _v.Keys];
}

public static class BuiltinFuncs
{
    /// <summary>Functions available to text/template nodes.</summary>
    public static FuncMap Template { get; } = new();
    /// <summary>Functions available to every script engine.</summary>
    public static FuncMap Script { get; } = new();

    static BuiltinFuncs() => Template.Register("escape", (Func<string, string>)Escape);

    public static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
}
