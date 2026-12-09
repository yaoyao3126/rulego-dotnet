using System.Collections;
using System.Numerics;
using System.Text.Json;
namespace RuleGo.Utils;

/// <summary>encoding/json.Marshal with HTML escaping off: sorted map keys, declaration-ordered fields, omitempty.</summary>
internal sealed class GoJsonWriter
{
    private readonly StringBuilder _sb = new();
    private readonly bool _indent;

    private GoJsonWriter(bool indent) => _indent = indent;

    public static string Write(object? value, bool indent)
    {
        var w = new GoJsonWriter(indent);
        w.Value(value, 0);
        return w._sb.ToString();
    }

    private delegate void ScalarWriter(GoJsonWriter w, object value, int depth);

    private static void Text(GoJsonWriter w, string s) => WriteString(w._sb, s);
    private static void Number(GoJsonWriter w, object n) => w._sb.Append(((IFormattable)n).ToString(null, CultureInfo.InvariantCulture));

    /// <summary>Writers for values of these exact types.</summary>
    private static readonly Dictionary<Type, ScalarWriter> Scalars = new()
    {
        [typeof(string)] = (w, v, _) => Text(w, (string)v),
        [typeof(bool)] = (w, v, _) => w._sb.Append((bool)v ? "true" : "false"),
        [typeof(double)] = (w, v, _) => w._sb.Append(FormatFloat((double)v)),
        [typeof(float)] = (w, v, _) => w._sb.Append(FormatFloat((float)v, true)),
        [typeof(int)] = (w, v, _) => Number(w, v), [typeof(long)] = (w, v, _) => Number(w, v), [typeof(short)] = (w, v, _) => Number(w, v),
        [typeof(sbyte)] = (w, v, _) => Number(w, v), [typeof(uint)] = (w, v, _) => Number(w, v), [typeof(ulong)] = (w, v, _) => Number(w, v),
        [typeof(ushort)] = (w, v, _) => Number(w, v), [typeof(byte)] = (w, v, _) => Number(w, v), [typeof(decimal)] = (w, v, _) => Number(w, v),
        [typeof(BigInteger)] = (w, v, _) => Number(w, v),
        [typeof(byte[])] = (w, v, _) => Text(w, Convert.ToBase64String((byte[])v)),
        [typeof(Metadata)] = (w, v, depth) => w.Value(((Metadata)v).ReadOnlyValues(), depth),
        [typeof(SharedData)] = (w, v, _) => Text(w, ((SharedData)v).ToJsonString()),
        [typeof(NodeStatus)] = (w, v, _) => Text(w, Enum.IsDefined((NodeStatus)v) ? v.ToString()!.ToLowerInvariant() : "none"),
        [typeof(DateTimeOffset)] = (w, v, _) => Text(w, GoTime.Rfc3339((DateTimeOffset)v)),
        [typeof(DateTime)] = (w, v, _) => Text(w, GoTime.Rfc3339(new DateTimeOffset((DateTime)v))),
        [typeof(Guid)] = (w, v, _) => Text(w, v.ToString()!),
        [typeof(TimeSpan)] = (w, v, _) => w._sb.Append(((TimeSpan)v).Ticks * 100),
        [typeof(JsonElement)] = (w, v, depth) => w.Value(GoJson.Parse(((JsonElement)v).GetRawText()), depth),
    };

    private void Value(object? value, int depth)
    {
        if (value is null) { _sb.Append("null"); return; }
        if (Scalars.TryGetValue(value.GetType(), out var scalar)) { scalar(this, value, depth); return; }
        switch (value)
        {
            case Enum e: _sb.Append(Convert.ToInt64(e, CultureInfo.InvariantCulture)); return;
            case Delegate: throw new RuleGoException("json: unsupported type: func");
            case Exception: _sb.Append("{}"); return;
        }
        if (Entries(value) is { } entries) Container('{', '}', entries.OrderBy(e => e.Key, Utf8Order).Select(e => ((string?)e.Key, e.Value)), depth);
        else if (value is IEnumerable seq) Container('[', ']', seq.Cast<object?>().Select(x => ((string?)null, x)), depth);
        else Container('{', '}', Fields(value), depth);
    }

    /// <summary>A map's entries with string keys, or null when <paramref name="value"/> is not a map.</summary>
    private static IEnumerable<(string Key, object? Value)>? Entries(object value) => value switch
    {
        IDictionary d => d.Keys.Cast<object>().Select(k => (Str.ToString(k), d[k])),
        IList => null,
        IEnumerable<KeyValuePair<string, string>> d => d.Select(e => (e.Key, (object?)e.Value)),
        IEnumerable<KeyValuePair<string, object?>> d => d.Select(e => (e.Key, e.Value)),
        _ => null,
    };

    private static IEnumerable<(string?, object?)> Fields(object value) =>
        JsonProps.Of(value.GetType()).Select(p => (p, v: p.Info.GetValue(value))).Where(x => !(x.p.OmitEmpty && IsEmpty(x.v))).Select(x => ((string?)x.p.Name, x.v));

    /// <summary>An object or array: items separated by commas, one per line when indenting; a null key writes no key.</summary>
    private void Container(char open, char close, IEnumerable<(string? Key, object? Value)> items, int depth)
    {
        _sb.Append(open);
        var any = false;
        foreach (var (key, value) in items)
        {
            if (any) _sb.Append(',');
            any = true;
            NewLine(depth + 1);
            if (key is not null) { WriteString(_sb, key); _sb.Append(_indent ? ": " : ":"); }
            Value(value, depth + 1);
        }
        if (any) NewLine(depth);
        _sb.Append(close);
    }

    private void NewLine(int depth)
    {
        if (_indent) _sb.Append('\n').Append(' ', depth * 2);
    }

    private static bool IsEmpty(object? v) => v switch
    {
        null => true,
        string s => s.Length == 0,
        bool b => !b,
        int i => i == 0,
        long l => l == 0,
        double d => d == 0,
        ICollection c => c.Count == 0,
        _ => false,
    };

    private static readonly IComparer<string> Utf8Order = Comparer<string>.Create(CompareUtf8);

    /// <summary>Go sorts map keys by their UTF-8 bytes, which puts surrogate pairs after every BMP character.</summary>
    internal static int CompareUtf8(string a, string b)
    {
        for (int i = 0, n = Math.Min(a.Length, b.Length); i < n; i++)
        {
            char x = a[i], y = b[i];
            if (x == y) continue;
            bool sx = char.IsSurrogate(x), sy = char.IsSurrogate(y);
            return sx != sy ? (sx ? 1 : -1) : x - y;
        }
        return a.Length - b.Length;
    }

    private static readonly Dictionary<char, string> Escapes = new()
    {
        ['"'] = "\\\"", ['\\'] = "\\\\", ['\n'] = "\\n", ['\r'] = "\\r", ['\t'] = "\\t", ['\b'] = "\\b", ['\f'] = "\\f",
    };

    internal static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) sb.Append(c).Append(s[++i]);
            else AppendChar(sb, c);
        }
        sb.Append('"');
    }

    /// <summary>One UTF-16 unit outside a surrogate pair: escaped, \u-coded when a control or line separator, U+FFFD when a lone surrogate.</summary>
    private static void AppendChar(StringBuilder sb, char c)
    {
        if (Escapes.TryGetValue(c, out var escape)) sb.Append(escape);
        else if (c < ' ' || c is '\u2028' or '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
        else sb.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
    }

    /// <summary>encoding/json float formatting: plain notation unless the exponent is below -6 or at least 21, judged at the value's own precision.</summary>
    internal static string FormatFloat(double d, bool single = false)
    {
        if (!double.IsFinite(d)) throw new RuleGoException("json: unsupported value: " + GoStrconv.FormatPlain(d));
        var exponent = single ? Outside(Math.Abs((float)d), 1e-6f, 1e21f) : Outside(Math.Abs(d), 1e-6, 1e21);
        return exponent ? Exponent(d, single) : GoStrconv.FormatPlain(d, single);
    }

    private static bool Outside<T>(T abs, T low, T high) where T : IFloatingPoint<T> => abs != T.Zero && (abs < low || abs >= high);

    /// <summary>Shortest digits in e notation, with Go's "e-7" (not "e-07") for small exponents.</summary>
    private static string Exponent(double d, bool single)
    {
        var (digits, exp) = GoStrconv.Digits(Math.Abs(d), -1, single);
        var suffix = exp < 0 ? "-" + (-exp).ToString(CultureInfo.InvariantCulture) : "+" + exp.ToString("00", CultureInfo.InvariantCulture);
        return (d < 0 ? "-" : "") + GoStrconv.Mantissa(digits) + "e" + suffix;
    }
}
