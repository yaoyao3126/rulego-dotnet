using System.Collections;
namespace RuleGo.Utils;

/// <summary>
/// The predefined functions of Go's text/template (except and/or, which GoTemplate evaluates lazily, and call).
/// Strings are indexed, sliced and measured in UTF-8 bytes, comparisons follow Go's basic kinds, and the escapers
/// match html/template's HTMLEscapeString, JSEscapeString and net/url's QueryEscape.
/// </summary>
internal static class GoTemplateBuiltins
{
    private static readonly Dictionary<string, Func<object?[], object?>> Table = new(StringComparer.Ordinal)
    {
        ["not"] = a => !IsTrue(Exactly("not", a, 1)[0]),
        ["len"] = a => Len(Exactly("len", a, 1)[0]),
        ["index"] = a => Index(AtLeast("index", a, 1)),
        ["slice"] = a => Slice(AtLeast("slice", a, 1)),
        ["print"] = a => GoFmt.Sprint(a),
        ["println"] = a => GoFmt.Sprintln(a),
        ["printf"] = a => GoFmt.Sprintf(AtLeast("printf", a, 1)[0] as string ?? throw Error("printf", "wrong type for value; expected string"), a[1..]),
        ["html"] = a => HtmlEscape(Text(a)),
        ["js"] = a => JsEscape(Text(a)),
        ["urlquery"] = a => QueryEscape(Text(a)),
        ["eq"] = a => Eq(AtLeast("eq", a, 1)),
        ["ne"] = a => !Eq(Exactly("ne", a, 2)),
        ["lt"] = a => Less("lt", Exactly("lt", a, 2)),
        ["le"] = a => Less("le", Exactly("le", a, 2)) || Eq(a),
        ["gt"] = a => !(Less("gt", Exactly("gt", a, 2)) || Eq(a)),
        ["ge"] = a => !Less("ge", Exactly("ge", a, 2)),
    };

    public static bool IsDefined(string name) => Table.ContainsKey(name) || name is "and" or "or" or "call";

    public static object? Call(string name, object?[] args) =>
        Table.TryGetValue(name, out var fn) ? fn(args) : throw new RuleGoException($"template: function \"{name}\" not defined");

    /// <summary>Go's truth: false, 0, nil and empty strings, lists and maps are false.</summary>
    public static bool IsTrue(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        ICollection c => c.Count > 0,
        IReadOnlyCollection<KeyValuePair<string, string>> c => c.Count > 0,
        _ => !ExprRuntime.IsNumber(v) || ExprRuntime.ToFloat(v) != 0,
    };

    private static object?[] Exactly(string name, object?[] a, int n) =>
        a.Length == n ? a : throw new RuleGoException($"wrong number of args for {name}: want {n} got {a.Length}");

    private static object?[] AtLeast(string name, object?[] a, int n) =>
        a.Length >= n ? a : throw new RuleGoException($"wrong number of args for {name}: want at least {n} got {a.Length}");

    private static RuleGoException Error(string name, string message) => new($"error calling {name}: {message}");

    /// <summary>html, js and urlquery take one string as is, anything else through fmt.Sprint.</summary>
    private static string Text(object?[] a) => a is [string s] ? s : GoFmt.Sprint(a);

    private static long Len(object? v) => v switch
    {
        string s => Encoding.UTF8.GetByteCount(s),
        byte[] b => b.Length,
        ICollection c => c.Count,
        IReadOnlyCollection<KeyValuePair<string, string>> c => c.Count,
        null => throw Error("len", "len of nil pointer"),
        _ => throw Error("len", $"len of type {GoFmt.TypeName(v)}"),
    };

    private static object? Index(object?[] a)
    {
        var item = a[0];
        foreach (var key in a.Skip(1)) item = IndexOne(item, key);
        return item;
    }

    private static object? IndexOne(object? item, object? key) => item switch
    {
        byte[] b => (long)b[Position("index", key, b.Length - 1)],
        IList l => l[Position("index", key, l.Count - 1)],
        string s => IndexOne(Encoding.UTF8.GetBytes(s), key),
        IDictionary or IReadOnlyDictionary<string, string> => MapIndex(item, key),
        null => throw Error("index", "index of untyped nil"),
        _ => throw Error("index", $"can't index item of type {GoFmt.TypeName(item)}"),
    };

    /// <summary>A missing key, or a key that is not a string, has no value.</summary>
    private static object? MapIndex(object map, object? key)
    {
        if (key is not string k) return null;
        if (map is IDictionary m) return m.Contains(k) ? m[k] : null;
        return ((IReadOnlyDictionary<string, string>)map).GetValueOrDefault(k);
    }

    /// <summary>An integer index in 0..max, or Go's error.</summary>
    private static int Position(string name, object? key, int max)
    {
        if (key is not (long or int)) throw Error(name, $"cannot index slice/array with type {GoFmt.TypeName(key)}");
        var i = Convert.ToInt64(key, CultureInfo.InvariantCulture);
        return i >= 0 && i <= max ? (int)i : throw Error(name, $"index out of range: {i}");
    }

    private static object? Slice(object?[] a)
    {
        var bounds = a[1..];
        if (bounds.Length > 3) throw Error("slice", $"too many slice indexes: {bounds.Length}");
        switch (a[0])
        {
            case IList l:
                {
                    var (start, end) = Range(bounds, l.Count);
                    return l.Cast<object?>().Skip(start).Take(end - start).ToList();
                }
            case string str:
                {
                    var bytes = Encoding.UTF8.GetBytes(str);
                    var (start, end) = Range(bounds, bytes.Length);
                    return Encoding.UTF8.GetString(bytes, start, end - start);
                }
            case null: throw Error("slice", "slice of untyped nil");
            default: throw Error("slice", $"can't slice item of type {GoFmt.TypeName(a[0])}");
        }
    }

    /// <summary>slice x i j: 0 ≤ i ≤ j ≤ len.</summary>
    private static (int Start, int End) Range(object?[] bounds, int length)
    {
        var start = bounds.Length > 0 ? Position("slice", bounds[0], length) : 0;
        var end = bounds.Length > 1 ? Position("slice", bounds[1], length) : length;
        return start <= end ? (start, end) : throw Error("slice", $"invalid slice index: {start} > {end}");
    }

    private enum Kind { Invalid, Bool, Int, Float, String, Other }

    private static Kind KindOf(object? v) => v switch
    {
        null => Kind.Invalid,
        bool => Kind.Bool,
        long or int => Kind.Int,
        double or float => Kind.Float,
        string => Kind.String,
        _ => Kind.Other,
    };

    /// <summary>eq a b c...: a equals any of the rest. Different basic kinds are an error unless one side is nil.</summary>
    private static bool Eq(object?[] a)
    {
        if (a.Length < 2) throw Error("eq", "missing argument for comparison");
        return a.Skip(1).Any(b => EqOne(a[0], b));
    }

    private static bool EqOne(object? x, object? y)
    {
        var (kx, ky) = (KindOf(x), KindOf(y));
        if (kx != ky)
            return kx == Kind.Invalid || ky == Kind.Invalid ? false : throw Error("eq", $"incompatible types for comparison: {GoFmt.TypeName(x)} and {GoFmt.TypeName(y)}");
        return kx switch
        {
            Kind.Invalid => true,
            Kind.Int => Convert.ToInt64(x, CultureInfo.InvariantCulture) == Convert.ToInt64(y, CultureInfo.InvariantCulture),
            Kind.Float => Convert.ToDouble(x, CultureInfo.InvariantCulture) == Convert.ToDouble(y, CultureInfo.InvariantCulture),
            Kind.Other => throw Error("eq", $"non-comparable type {GoFmt.TypeName(x)}"),
            _ => x!.Equals(y),
        };
    }

    /// <summary>lt for ints, floats and strings of the same kind; anything else is Go's comparison error.</summary>
    private static bool Less(string name, object?[] a)
    {
        var (kx, ky) = (KindOf(a[0]), KindOf(a[1]));
        if (kx is Kind.Invalid or Kind.Other || ky is Kind.Invalid or Kind.Other) throw Error(name, "invalid type for comparison");
        if (kx != ky) throw Error(name, $"incompatible types for comparison: {GoFmt.TypeName(a[0])} and {GoFmt.TypeName(a[1])}");
        return kx switch
        {
            Kind.Int => Convert.ToInt64(a[0], CultureInfo.InvariantCulture) < Convert.ToInt64(a[1], CultureInfo.InvariantCulture),
            Kind.Float => Convert.ToDouble(a[0], CultureInfo.InvariantCulture) < Convert.ToDouble(a[1], CultureInfo.InvariantCulture),
            Kind.String => string.CompareOrdinal((string)a[0]!, (string)a[1]!) < 0,
            _ => throw Error(name, "invalid type for comparison"),
        };
    }

    /// <summary>template.HTMLEscapeString.</summary>
    internal static string HtmlEscape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c switch { '&' => "&amp;", '\'' => "&#39;", '<' => "&lt;", '>' => "&gt;", '"' => "&#34;", '\0' => "�", _ => c.ToString() });
        return sb.ToString();
    }

    /// <summary>template.JSEscapeString.</summary>
    internal static string JsEscape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes()) sb.Append(JsEscapeRune(r));
        return sb.ToString();
    }

    private static string JsEscapeRune(Rune r) => r.Value switch
    {
        '\\' => "\\\\", '\'' => "\\'", '"' => "\\\"",
        _ when NeedsUnicodeEscape(r) => $"\\u{r.Value:X4}",
        _ => r.ToString(),
    };

    /// <summary>Controls, the HTML-significant &lt; &gt; &amp; =, and runes Go does not consider printable.</summary>
    private static bool NeedsUnicodeEscape(Rune r) =>
        r.Value < 0x20 || (r.IsBmp && "<>&=".Contains((char)r.Value, StringComparison.Ordinal)) || Rune.IsControl(r)
        || Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned;

    /// <summary>url.QueryEscape: unreserved characters stay, space becomes '+', the rest %XX of the UTF-8 bytes.</summary>
    internal static string QueryEscape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~') sb.Append((char)b);
            else if (b == ' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
