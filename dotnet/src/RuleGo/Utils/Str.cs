using System.Text.RegularExpressions;
namespace RuleGo.Utils;

public static partial class Str
{
    public const string VarPrefix = "${", VarSuffix = "}";
    private const string RandomAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    [GeneratedRegex(@"\$\{ *([^}]+) *\}")]
    internal static partial Regex TplVar { get; }

    /// <summary>Replaces ${key} with its value; unknown keys, or no dictionary at all, leave the placeholder.</summary>
    public static string SprintfDict(string original, IReadOnlyDictionary<string, string>? dict) =>
        dict is null ? original : TplVar.Replace(original, m => dict.TryGetValue(m.Groups[1].Value.Trim(), out var v) ? v : m.Value);

    public static string RandomStr(int length) => Random.Shared.GetString(RandomAlphabet, length);

    /// <summary>Converts any value to its message text; values that cannot be represented become empty.</summary>
    public static string ToString(object? input)
    {
        try { return ToStringOrThrow(input); }
        catch (RuleGoException) { return ""; }
    }

    /// <summary>Converts any value to its message text: scalars as Go's str.ToString writes them, an error by its message, anything else as JSON.</summary>
    public static string ToStringOrThrow(object? input) => input switch
    {
        null => "",
        string s => s,
        _ when Texts.TryGetValue(input.GetType(), out var text) => text(input),
        Exception e => e.Message,
        _ => GoJson.Serialize(input),
    };

    private static string Integer(object n) => ((IFormattable)n).ToString(null, CultureInfo.InvariantCulture);

    /// <summary>Text of values of these exact types.</summary>
    private static readonly Dictionary<Type, Func<object, string>> Texts = new()
    {
        [typeof(bool)] = v => (bool)v ? "true" : "false",
        [typeof(double)] = v => GoStrconv.FormatPlain((double)v),
        [typeof(float)] = v => GoStrconv.FormatPlain((float)v, true),
        [typeof(int)] = Integer, [typeof(long)] = Integer, [typeof(short)] = Integer, [typeof(byte)] = Integer, [typeof(sbyte)] = Integer,
        [typeof(uint)] = Integer, [typeof(ulong)] = Integer, [typeof(ushort)] = Integer, [typeof(decimal)] = Integer,
        [typeof(System.Numerics.BigInteger)] = Integer,
        [typeof(byte[])] = v => Encoding.UTF8.GetString((byte[])v),
        [typeof(SharedData)] = v => ((SharedData)v).Get(),
        [typeof(NodeStatus)] = v => v.ToString()!.ToLowerInvariant(),
        [typeof(TimeSpan)] = v => GoDuration((TimeSpan)v),
    };

    /// <summary>time.Duration.String().</summary>
    public static string GoDuration(TimeSpan d)
    {
        var ns = d.Ticks * 100;
        if (ns == 0) return "0s";
        var neg = ns < 0 ? "-" : "";
        var abs = Math.Abs((double)ns);
        static string F(double v) => Math.Round(v, 9).ToString("0.#########", CultureInfo.InvariantCulture);
        if (abs < 1e3) return $"{neg}{abs}ns";
        if (abs < 1e6) return $"{neg}{F(abs / 1e3)}µs";
        if (abs < 1e9) return $"{neg}{F(abs / 1e6)}ms";
        var h = (long)(abs / 3600e9);
        var m = (long)(abs / 60e9) % 60;
        var s = F(abs / 1e9 - h * 3600 - m * 60);
        return neg + (h > 0 ? $"{h}h{m}m{s}s" : m > 0 ? $"{m}m{s}s" : $"{s}s");
    }

    public static Dictionary<string, string> ToStringMap(object? input)
    {
        switch (input)
        {
            case Dictionary<string, string> m: return m;
            case IEnumerable<KeyValuePair<string, string>> ro: return new(ro);
            case IEnumerable<KeyValuePair<string, object?>> o: return o.ToDictionary(p => p.Key, p => ToString(p.Value));
            case System.Collections.IDictionary d:
                var r = new Dictionary<string, string>();
                foreach (System.Collections.DictionaryEntry e in d) r[ToString(e.Key)] = ToString(e.Value);
                return r;
            case string s:
                try { return GoJson.Deserialize<Dictionary<string, string>>(s) ?? []; }
                catch (RuleGoException) { return []; }
            default: return [];
        }
    }

    public static bool CheckHasVar(string s) => s.Contains(VarPrefix, StringComparison.Ordinal) && s.Contains('}');

    /// <summary>Rewrites ? placeholders as $1, $2, ... for postgres.</summary>
    public static string ConvertDollarPlaceholder(string sql, string dbType)
    {
        if (dbType != "postgres") return sql;
        var n = 0;
        return QuestionMark.Replace(sql, _ => $"${++n}");
    }

    [GeneratedRegex(@"\?")] private static partial Regex QuestionMark { get; }

    public static string RemoveBraces(string s) => s.Replace("${", "").Replace("}", "").Replace(" ", "");
    public static string ToLowerFirst(string s) => s.Length == 0 ? "" : char.ToLowerInvariant(s[0]) + s[1..];

    public static List<string> ParseVarsWithBraces(string prefix, string s) => Distinct(Regex.Matches(s, @"\$\{" + prefix + @"\.([^\}]+)\}"));
    public static List<string> ParseVars(string prefix, string s) => Distinct(Regex.Matches(s, prefix + @"\.([0-9A-Za-z_]+)"));
    private static List<string> Distinct(MatchCollection m) => [.. m.Select(x => x.Groups[1].Value).Distinct()];
}
