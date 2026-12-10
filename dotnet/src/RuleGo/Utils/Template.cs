namespace RuleGo.Utils;

/// <summary>A configuration value that may contain ${expr} placeholders.</summary>
public abstract class Template
{
    public abstract bool HasVar { get; }
    public abstract object? Execute(IReadOnlyDictionary<string, object?>? env);
    public virtual string ExecuteAsString(IReadOnlyDictionary<string, object?>? env)
    {
        try { return Str.ToString(Execute(env)); }
        catch (Exception e) when (e is RuleGoException or InvalidCastException) { return ""; }
    }

    /// <summary>Go's ExecuteFn: builds the data only when the template has variables.</summary>
    public object? ExecuteFn(Func<IReadOnlyDictionary<string, object?>?>? data) => Execute(HasVar ? data?.Invoke() : null);

    public string ExecuteFnAsString(Func<IReadOnlyDictionary<string, object?>?>? data) => ExecuteAsString(HasVar ? data?.Invoke() : null);

    /// <summary>Picks the cheapest representation: literal, single expression, or mixed text.</summary>
    public static Template Create(object? tmpl, Func<string, string>? include = null)
    {
        if (tmpl is not string s) return new AnyTemplate(tmpl);
        var t = s.Trim();
        if (t.StartsWith("${", StringComparison.Ordinal) && t.EndsWith('}'))
        {
            var middle = t[2..^1];
            if (!middle.Contains("${", StringComparison.Ordinal) && !middle.Contains('}')) return new ExprTemplate(s, include);
        }
        return Str.CheckHasVar(s) ? new MixedTemplate(s, include) : new LiteralTemplate(s);
    }

    /// <summary>Replaces ${a.b} path references; unknown paths are left untouched. No expression evaluation.</summary>
    public static string Replace(string tmpl, IReadOnlyDictionary<string, object?> vars) =>
        !tmpl.Contains("${", StringComparison.Ordinal) ? tmpl
            : Str.TplVar.Replace(tmpl, m => Maps.Get(vars, m.Value[(m.Value.IndexOf('{') + 1)..^1].Trim()) is { } v ? Str.ToString(v) : m.Value);

    private protected static Dict BuildEnv(IReadOnlyDictionary<string, object?>? env, Func<string, string>? include)
    {
        var e = env is null ? new Dict() : new Dict(env);
        e["include"] = include ?? RemoteContent.Include;
        e["fileExists"] = (Func<string, bool>)(p => File.Exists(p) || Directory.Exists(p));
        return e;
    }
}

public sealed class LiteralTemplate(string tmpl) : Template
{
    public override bool HasVar => false;
    public override object? Execute(IReadOnlyDictionary<string, object?>? env) => tmpl;
    public override string ExecuteAsString(IReadOnlyDictionary<string, object?>? env) => tmpl;
}

public sealed class AnyTemplate(object? value) : Template
{
    public override bool HasVar => false;
    public override object? Execute(IReadOnlyDictionary<string, object?>? env) => value;
}

public sealed class ExprTemplate : Template
{
    private readonly ExprProgram _program;
    private readonly Func<string, string>? _include;

    public string Source { get; }

    public ExprTemplate(string tmpl, Func<string, string>? include = null)
    {
        Source = Unwrap(tmpl);
        _include = include;
        _program = ExprProgram.Compile(Source);
    }

    /// <summary>Strips ${ } wrappers that are outside double quotes.</summary>
    private static string Unwrap(string tmpl)
    {
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < tmpl.Length; i++)
        {
            var c = tmpl[i];
            if (c == '"') quoted = !quoted;
            else if (c == '\\') { i = Escaped(tmpl, i, sb); continue; }
            else if (!quoted && WrapperEnd(tmpl, i) is var end and >= 0) { sb.Append(tmpl, i + 2, end - i - 2); i = end; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Copies a backslash and the character it escapes; returns the index of the last one copied.</summary>
    private static int Escaped(string tmpl, int i, StringBuilder sb)
    {
        if (i + 1 < tmpl.Length) sb.Append(tmpl[i]).Append(tmpl[i + 1]);
        return i + 1;
    }

    /// <summary>The index of the "}" closing a "${" at <paramref name="i"/>, or -1.</summary>
    private static int WrapperEnd(string tmpl, int i) =>
        tmpl[i] == '$' && i + 1 < tmpl.Length && tmpl[i + 1] == '{' ? tmpl.IndexOf('}', i + 2) : -1;

    public override bool HasVar => true;
    public override object? Execute(IReadOnlyDictionary<string, object?>? env) => _program.Run(BuildEnv(env, _include));
}

public sealed class MixedTemplate : Template
{
    private readonly record struct Part(string Text, string? Expr);
    private readonly List<Part> _parts = [];
    private readonly ConcurrentDictionary<string, ExprProgram> _programs = new();
    private readonly Func<string, string>? _include;

    public MixedTemplate(string tmpl, Func<string, string>? include = null)
    {
        _include = include;
        HasVar = tmpl.Contains("${", StringComparison.Ordinal);
        var last = 0;
        while (true)
        {
            var start = tmpl.IndexOf("${", last, StringComparison.Ordinal);
            var end = start < 0 ? -1 : tmpl.IndexOf('}', start + 2);
            if (end < 0) break;
            _parts.Add(new(tmpl[last..start], tmpl[(start + 2)..end]));
            last = end + 1;
        }
        _parts.Add(new(tmpl[last..], null));
    }

    public override bool HasVar { get; }

    public override object? Execute(IReadOnlyDictionary<string, object?>? env)
    {
        if (_parts.Count == 1) return _parts[0].Text;
        var e = BuildEnv(env, _include);
        var sb = new StringBuilder();
        foreach (var (text, expr) in _parts)
        {
            sb.Append(text);
            if (expr is null) continue;
            ExprProgram p;
            try { p = _programs.GetOrAdd(expr, ExprProgram.Compile); }
            catch (RuleGoException ex) { throw new RuleGoException($"failed to compile expression '{expr}': {ex.Message}", ex); }
            sb.Append(Str.ToString(p.Run(e)));
        }
        return sb.ToString();
    }
}

internal static class RemoteContent
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly ConcurrentDictionary<string, (string Content, DateTime Expires)> Cache = new();

    public static string Include(string path)
    {
        if (path.StartsWith("http://", StringComparison.Ordinal) || path.StartsWith("https://", StringComparison.Ordinal)) return Fetch(path);
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }

    private static string Fetch(string url)
    {
        if (Cache.TryGetValue(url, out var c) && DateTime.UtcNow < c.Expires) return c.Content;
        try
        {
            using var resp = Http.Send(new HttpRequestMessage(HttpMethod.Get, url));
            if (!resp.IsSuccessStatusCode) { StdLogger.Default.Warn($"template include: fetch remote {url} returned status {(int)resp.StatusCode}"); return ""; }
            using var reader = new StreamReader(resp.Content.ReadAsStream());
            var content = reader.ReadToEnd();
            Cache[url] = (content, DateTime.UtcNow.AddSeconds(30));
            return content;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            StdLogger.Default.Warn($"template include: fetch remote {url} failed: {e.Message}");
            return "";
        }
    }
}
