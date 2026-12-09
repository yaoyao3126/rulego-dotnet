using System.Collections;
namespace RuleGo.Utils;

/// <summary>expr-lang's built-in functions, predicates (all, map, reduce, ...) and time methods.</summary>
internal static class ExprBuiltins
{
    /// <param name="Result">The static kind of the result, "" when it depends on the arguments.</param>
    public readonly record struct Builtin(int Min, int Max, string Result, Func<object?[], object?> Fn);

    public static readonly Dictionary<string, Builtin> Table =
        new[] { Numbers(), Conversions(), Strings(), Collections(), Times(), Bits() }.SelectMany(g => g).ToDictionary(e => e.Item1, e => e.Item2);

    private static (string Name, Builtin Fn) F(string name, int min, int max, Func<object?[], object?> fn, string result = "") => (name, new(min, max, result, fn));

    private static string S(object? v, string fn) => v as string ?? throw new RuleGoException($"invalid argument for {fn} (type {ExprRuntime.TypeName(v)})");
    private static IList A(object? v, string fn) => v as IList ?? throw new RuleGoException($"cannot {fn} from {ExprRuntime.TypeName(v)}");
    private static int I(object? v) => (int)ExprRuntime.ToInt(v);
    private static double Num(object? v, string fn) => ExprRuntime.IsNumber(v) ? ExprRuntime.ToFloat(v) : throw new RuleGoException($"invalid argument for {fn} (type {ExprRuntime.TypeName(v)})");

    /// <summary>Argument <paramref name="i"/>, or <paramref name="absent"/> when the call has fewer.</summary>
    private static object? Opt(object?[] a, int i, object? absent) => a.Length > i ? a[i] : absent;

    private static IEnumerable<(string, Builtin)> Numbers() =>
    [
        F("abs", 1, 1, a => ExprRuntime.IsInt(a[0]) ? (object)Math.Abs(ExprRuntime.ToInt(a[0])) : Math.Abs(Num(a[0], "abs"))),
        F("ceil", 1, 1, a => Math.Ceiling(Num(a[0], "ceil")), "float64"),
        F("floor", 1, 1, a => Math.Floor(Num(a[0], "floor")), "float64"),
        F("round", 1, 1, a => Math.Round(Num(a[0], "round"), MidpointRounding.AwayFromZero), "float64"),
        F("max", 1, int.MaxValue, a => Flat(a).DefaultIfEmpty().Aggregate((x, y) => ExprRuntime.Compare(x, y, ">") >= 0 ? x : y)),
        F("min", 1, int.MaxValue, a => Flat(a).DefaultIfEmpty().Aggregate((x, y) => ExprRuntime.Compare(x, y, "<") <= 0 ? x : y)),
        F("mean", 1, int.MaxValue, a => Flat(a).DefaultIfEmpty(0.0).Average(ExprRuntime.ToFloat), "float64"),
        F("median", 1, int.MaxValue, Median, "float64"),
    ];

    private static object Median(object?[] a)
    {
        var v = Flat(a).Select(ExprRuntime.ToFloat).Order().ToArray();
        if (v.Length == 0) return 0.0;
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static IEnumerable<(string, Builtin)> Conversions() =>
    [
        F("len", 1, 1, a => Len(a[0]), "int"),
        F("type", 1, 1, a => TypeOf(a[0]), "string"),
        F("int", 1, 1, a => ToInt(a[0]), "int"),
        F("float", 1, 1, a => ToFloat(a[0]), "float64"),
        F("string", 1, 1, a => GoFmt.V(a[0]), "string"),
        F("toJSON", 1, 1, a => GoJson.Serialize(a[0], true).Replace("<", "\\u003c", StringComparison.Ordinal).Replace(">", "\\u003e", StringComparison.Ordinal).Replace("&", "\\u0026", StringComparison.Ordinal), "string"),
        F("fromJSON", 1, 1, a => GoJson.Parse(S(a[0], "fromJSON"))),
        F("toBase64", 1, 1, a => Convert.ToBase64String(Encoding.UTF8.GetBytes(S(a[0], "toBase64"))), "string"),
        F("fromBase64", 1, 1, a => FromBase64(S(a[0], "fromBase64")), "string"),
    ];

    /// <summary>Runes of a string, entries of a map, elements of a list.</summary>
    private static long Len(object? v) => v switch
    {
        string s => s.EnumerateRunes().Count(),
        ICollection c => c.Count,
        IReadOnlyCollection<KeyValuePair<string, string>> c => c.Count,
        _ => throw new RuleGoException($"invalid argument for len (type {ExprRuntime.TypeName(v)})"),
    };

    private static readonly Dictionary<Type, string> TypeNames = new()
    {
        [typeof(bool)] = "bool", [typeof(string)] = "string", [typeof(double)] = "float", [typeof(float)] = "float",
        [typeof(DateTimeOffset)] = "time.Time", [typeof(TimeSpan)] = "time.Duration",
    };

    /// <summary>type(x): expr-lang's kind names.</summary>
    private static string TypeOf(object? v) => v switch
    {
        null => "nil",
        _ when TypeNames.TryGetValue(v.GetType(), out var name) => name,
        _ when ExprRuntime.IsInt(v) => "int",
        IDictionary or IReadOnlyDictionary<string, string> => "map",
        IList => "array",
        Delegate => "func",
        _ => v.GetType().Name,
    };

    private static long ToInt(object? v) => v switch
    {
        string s => long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : throw new RuleGoException($"invalid operation: int({s})"),
        TimeSpan d => d.Ticks * 100,
        _ => ExprRuntime.ToInt(v),
    };

    private static double ToFloat(object? v) => v is not string s ? ExprRuntime.ToFloat(v)
        : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : throw new RuleGoException($"invalid operation: float({s})");

    private static string FromBase64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch (FormatException) { throw new RuleGoException("illegal base64 data at input byte 0"); }
    }

    private static IEnumerable<(string, Builtin)> Strings() =>
    [
        F("trim", 1, 2, a => a.Length == 1 ? S(a[0], "trim").Trim() : S(a[0], "trim").Trim(S(a[1], "trim").ToCharArray()), "string"),
        F("trimPrefix", 1, 2, a => TrimPrefix(S(a[0], "trimPrefix"), S(Opt(a, 1, " "), "trimPrefix")), "string"),
        F("trimSuffix", 1, 2, a => TrimSuffix(S(a[0], "trimSuffix"), S(Opt(a, 1, " "), "trimSuffix")), "string"),
        F("upper", 1, 1, a => S(a[0], "upper").ToUpperInvariant(), "string"),
        F("lower", 1, 1, a => S(a[0], "lower").ToLowerInvariant(), "string"),
        F("split", 2, 3, a => Split(S(a[0], "split"), S(a[1], "split"), I(Opt(a, 2, -1L)), false)),
        F("splitAfter", 2, 3, a => Split(S(a[0], "splitAfter"), S(a[1], "splitAfter"), I(Opt(a, 2, -1L)), true)),
        F("replace", 3, 4, a => Replace(S(a[0], "replace"), S(a[1], "replace"), S(a[2], "replace"), I(Opt(a, 3, -1L))), "string"),
        F("repeat", 2, 2, a => Repeat(S(a[0], "repeat"), I(a[1])), "string"),
        F("join", 1, 2, a => string.Join(S(Opt(a, 1, ""), "join"), A(a[0], "join").Cast<object?>().Select(x => S(x, "join"))), "string"),
        F("indexOf", 2, 2, a => (long)S(a[0], "indexOf").IndexOf(S(a[1], "indexOf"), StringComparison.Ordinal), "int"),
        F("lastIndexOf", 2, 2, a => (long)S(a[0], "lastIndexOf").LastIndexOf(S(a[1], "lastIndexOf"), StringComparison.Ordinal), "int"),
        F("hasPrefix", 2, 2, a => S(a[0], "hasPrefix").StartsWith(S(a[1], "hasPrefix"), StringComparison.Ordinal), "bool"),
        F("hasSuffix", 2, 2, a => S(a[0], "hasSuffix").EndsWith(S(a[1], "hasSuffix"), StringComparison.Ordinal), "bool"),
    ];

    private static string TrimPrefix(string s, string prefix) => s.StartsWith(prefix, StringComparison.Ordinal) ? s[prefix.Length..] : s;

    private static string TrimSuffix(string s, string suffix) => s.EndsWith(suffix, StringComparison.Ordinal) ? s[..^suffix.Length] : s;

    /// <summary>strings.Replace: the first <paramref name="count"/> occurrences, all when negative.</summary>
    private static string Replace(string s, string old, string replacement, int count)
    {
        if (old.Length == 0) return BetweenRunes(s, replacement, count);
        if (count < 0) return s.Replace(old, replacement, StringComparison.Ordinal);
        var pos = 0;
        while (count-- > 0 && (pos = s.IndexOf(old, pos, StringComparison.Ordinal)) >= 0)
        {
            s = s[..pos] + replacement + s[(pos + old.Length)..];
            pos += replacement.Length;
        }
        return s;
    }

    /// <summary>An empty pattern matches before every rune and at the end.</summary>
    private static string BetweenRunes(string s, string replacement, int count)
    {
        var sb = new StringBuilder();
        var i = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            if (count < 0 || i++ < count) sb.Append(replacement);
            sb.Append(rune.ToString());
        }
        if (count < 0 || i < count) sb.Append(replacement);
        return sb.ToString();
    }

    private static string Repeat(string s, int n) =>
        n is >= 0 and <= 1_000_000 ? new StringBuilder().Insert(0, s, n).ToString() : throw new RuleGoException("memory budget exceeded");

    private static List<object?> Split(string s, string sep, int n, bool after)
    {
        var parts = sep.Length == 0 ? [.. s.EnumerateRunes().Select(r => r.ToString())] : n > 0 ? s.Split(sep, n) : s.Split(sep);
        return [.. parts.Select((p, i) => (object?)(after && i < parts.Length - 1 ? p + sep : p))];
    }

    private static IEnumerable<(string, Builtin)> Collections() =>
    [
        F("first", 1, 1, a => a[0] is IList { Count: > 0 } l ? l[0] : null),
        F("last", 1, 1, a => a[0] is IList { Count: > 0 } l ? l[^1] : null),
        F("get", 2, 2, a => Get(a[0], a[1])),
        F("take", 2, 2, a => A(a[0], "take").Cast<object?>().Take(I(a[1])).ToList()),
        F("keys", 1, 1, a => MapParts(a[0], "keys", m => m.Keys)),
        F("values", 1, 1, a => MapParts(a[0], "values", m => m.Values)),
        F("toPairs", 1, 1, a => ToPairs(a[0])),
        F("fromPairs", 1, 1, a => A(a[0], "fromPairs").Cast<IList>().ToDictionary(p => Str.ToString(p[0]), p => p[1])),
        F("reverse", 1, 1, a => A(a[0], "reverse").Cast<object?>().Reverse().ToList()),
        F("uniq", 1, 1, a => Uniq(A(a[0], "uniq"))),
        F("concat", 1, int.MaxValue, a => a.SelectMany(x => A(x, "concat").Cast<object?>()).ToList()),
        F("flatten", 1, 1, a => Flatten(A(a[0], "flatten")).ToList()),
        F("sort", 1, 2, a => Sort(A(a[0], "sort").Cast<object?>().Select(x => (x, x)), S(Opt(a, 1, "asc"), "sort"))),
    ];

    /// <summary>get(x, key): like x[key], except that a position out of range is nil instead of an error.</summary>
    private static object? Get(object? from, object? key)
    {
        if (from is not (IList or string)) return ExprRuntime.Fetch(from, key);
        try { return ExprRuntime.Fetch(from, key); }
        catch (RuleGoException) { return null; }
    }

    private static List<object?> MapParts(object? v, string fn, Func<IDictionary, ICollection> part) => v switch
    {
        IDictionary m => part(m).Cast<object?>().ToList(),
        IReadOnlyDictionary<string, string> m => part(m.ToDictionary()).Cast<object?>().ToList(),
        _ => throw new RuleGoException($"cannot get {fn} from {ExprRuntime.TypeName(v)}"),
    };

    private static List<object?> ToPairs(object? v) => v is IDictionary m
        ? m.Keys.Cast<object>().Select(k => (object?)new List<object?> { k, m[k] }).ToList()
        : throw new RuleGoException($"cannot transform {ExprRuntime.TypeName(v)} to pairs");

    private static List<object?> Uniq(IList list)
    {
        var r = new List<object?>();
        foreach (var x in list)
            if (!r.Any(y => ExprRuntime.Equal(x, y))) r.Add(x);
        return r;
    }

    private static IEnumerable<object?> Flat(IEnumerable<object?> a) => a.SelectMany(x => x is IList l ? Flat(l.Cast<object?>()) : [x]);
    private static IEnumerable<object?> Flatten(IList l) => l.Cast<object?>().SelectMany(x => x is IList i ? Flatten(i) : [x]);

    private static List<object?> Sort(IEnumerable<(object? Key, object? Value)> items, string order)
    {
        if (order is not ("asc" or "desc")) throw new RuleGoException($"invalid order {order}, expected asc or desc");
        var cmp = Comparer<object?>.Create((x, y) => ExprRuntime.Compare(x, y, "<"));
        return [.. (order == "desc" ? items.OrderByDescending(p => p.Key, cmp) : items.OrderBy(p => p.Key, cmp)).Select(p => p.Value)];
    }

    private static IEnumerable<(string, Builtin)> Times() =>
    [
        F("now", 0, 1, a => a is [TimeZoneInfo z] ? TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, z) : DateTimeOffset.Now),
        F("duration", 1, 1, a => GoTime.ParseDuration(S(a[0], "duration"))),
        F("date", 1, 3, a => DateTimeOffset.TryParse(S(a[0], "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : throw new RuleGoException($"invalid date {a[0]}")),
        F("timezone", 1, 1, a => TimeZoneInfo.FindSystemTimeZoneById(S(a[0], "timezone"))),
    ];

    private static IEnumerable<(string, Builtin)> Bits()
    {
        (string, Func<long, long, long>)[] binary =
        [
            ("bitand", (x, y) => x & y), ("bitor", (x, y) => x | y), ("bitxor", (x, y) => x ^ y), ("bitnand", (x, y) => x & ~y),
            ("bitshl", (x, y) => x << (int)y), ("bitshr", (x, y) => x >> (int)y), ("bitushr", (x, y) => x >>> (int)y),
        ];
        foreach (var (name, f) in binary) yield return F(name, 2, 2, a => f(ExprRuntime.ToInt(a[0]), ExprRuntime.ToInt(a[1])), "int");
        yield return F("bitnot", 1, 1, a => ~ExprRuntime.ToInt(a[0]), "int");
    }

    /// <summary>One predicate call: the list, the element expression run per element (# and #index bound), extra arguments.</summary>
    private sealed class PredicateRun(IList list, ExprProgram.Scope outer, List<ExprProgram.Eval> args)
    {
        public readonly ExprProgram.Scope Scope = outer.Predicate();
        public IList List => list;
        public IEnumerable<int> Indexes => Enumerable.Range(0, list.Count);
        public bool HasPredicate => args.Count > 1;

        public object? Value(int i)
        {
            Scope.Index = i;
            Scope.Item = list[i];
            return args[1](Scope);
        }

        public bool Test(int i) => Value(i) is bool b ? b : throw new RuleGoException("predicate should return boolean");

        /// <summary>Argument <paramref name="k"/> evaluated outside the predicate, or null when absent.</summary>
        public object? Extra(int k) => args.Count > k ? args[k](outer) : null;
        public bool HasExtra(int k) => args.Count > k;
    }

    private static readonly Dictionary<string, Func<PredicateRun, object?>> Predicates = new(StringComparer.Ordinal)
    {
        ["all"] = p => p.Indexes.All(p.Test),
        ["none"] = p => !p.Indexes.Any(p.Test),
        ["any"] = p => p.Indexes.Any(p.Test),
        ["one"] = p => p.Indexes.Count(p.Test) == 1,
        ["count"] = p => (long)p.Indexes.Count(i => p.HasPredicate ? p.Test(i) : p.List[i] is true),
        ["filter"] = p => p.Indexes.Where(p.Test).Select(i => p.List[i]).ToList(),
        ["map"] = p => p.Indexes.Select(p.Value).ToList(),
        ["find"] = p => p.Indexes.Where(p.Test).Select(i => p.List[i]).FirstOrDefault(),
        ["findIndex"] = p => p.Indexes.Where(p.Test).Select(i => (object?)(long)i).FirstOrDefault(),
        ["findLast"] = p => p.Indexes.Reverse().Where(p.Test).Select(i => p.List[i]).FirstOrDefault(),
        ["findLastIndex"] = p => p.Indexes.Reverse().Where(p.Test).Select(i => (object?)(long)i).FirstOrDefault(),
        ["sum"] = p => p.Indexes.Aggregate((object?)0L, (sum, i) => ExprRuntime.Arith(sum, p.HasPredicate ? p.Value(i) : p.List[i], "+")),
        ["groupBy"] = GroupBy,
        ["sortBy"] = p => Sort(p.Indexes.Select(i => (p.Value(i), p.List[i])).ToList(), (string?)p.Extra(2) ?? "asc"),
        ["reduce"] = Reduce,
    };

    public static ExprProgram.Eval Predicate(string name, List<ExprProgram.Eval> args)
    {
        var run = Predicates[name];
        return s => run(new PredicateRun(args[0](s) as IList ?? throw new RuleGoException($"builtin {name} takes only array"), s, args));
    }

    private static Dict GroupBy(PredicateRun p)
    {
        var groups = new Dict();
        foreach (var i in p.Indexes)
        {
            var key = Str.ToString(p.Value(i));
            if (!groups.TryGetValue(key, out var bucket)) groups[key] = bucket = new List<object?>();
            ((List<object?>)bucket!).Add(p.List[i]);
        }
        return groups;
    }

    /// <summary>reduce(list, #acc + #, initial): without an initial value the first element starts the accumulator.</summary>
    private static object? Reduce(PredicateRun p)
    {
        var start = 0;
        if (p.HasExtra(2)) p.Scope.Acc = p.Extra(2);
        else
        {
            if (p.List.Count == 0) throw new RuleGoException("reduce of empty array with no initial value");
            p.Scope.Acc = p.List[0];
            start = 1;
        }
        for (var i = start; i < p.List.Count; i++) p.Scope.Acc = p.Value(i);
        return p.Scope.Acc;
    }

    private static readonly Dictionary<string, Func<DateTimeOffset, List<object?>, object?>> DateMethods = new(StringComparer.Ordinal)
    {
        ["Unix"] = (t, _) => t.ToUnixTimeSeconds(),
        ["UnixMilli"] = (t, _) => t.ToUnixTimeMilliseconds(),
        ["Year"] = (t, _) => (long)t.Year,
        ["Month"] = (t, _) => (long)t.Month,
        ["Day"] = (t, _) => (long)t.Day,
        ["Hour"] = (t, _) => (long)t.Hour,
        ["Minute"] = (t, _) => (long)t.Minute,
        ["Second"] = (t, _) => (long)t.Second,
        ["Weekday"] = (t, _) => (long)t.DayOfWeek,
        ["UTC"] = (t, _) => t.ToUniversalTime(),
        ["Add"] = (t, a) => t + (TimeSpan)a[0]!,
        ["Sub"] = (t, a) => t - (DateTimeOffset)a[0]!,
        ["Before"] = (t, a) => t < (DateTimeOffset)a[0]!,
        ["After"] = (t, a) => t > (DateTimeOffset)a[0]!,
        ["Format"] = (t, a) => GoFormat.Time(t, (string)a[0]!),
    };

    private static readonly Dictionary<string, Func<TimeSpan, object?>> DurationMethods = new(StringComparer.Ordinal)
    {
        ["Seconds"] = d => d.TotalSeconds,
        ["Minutes"] = d => d.TotalMinutes,
        ["Hours"] = d => d.TotalHours,
        ["Milliseconds"] = d => (long)d.TotalMilliseconds,
        ["String"] = Str.GoDuration,
    };

    public static object? TimeMethod(object target, string name, List<object?> args) => target switch
    {
        DateTimeOffset t when DateMethods.TryGetValue(name, out var method) => method(t, args),
        TimeSpan d when DurationMethods.TryGetValue(name, out var method) => method(d),
        _ => throw new RuleGoException($"cannot call {name} on {target.GetType().Name}"),
    };
}

/// <summary>Go time layouts for the expression Format method.</summary>
internal static class GoFormat
{
    private static readonly (string Go, string Net)[] Layout =
    [
        ("2006", "yyyy"), ("January", "MMMM"), ("Jan", "MMM"), ("01", "MM"), ("Monday", "dddd"), ("Mon", "ddd"), ("02", "dd"), ("15", "HH"),
        ("03", "hh"), ("04", "mm"), ("05", "ss"), (".000000", ".ffffff"), (".000", ".fff"), ("PM", "tt"), ("Z07:00", "zzz"), ("-07:00", "zzz"),
    ];

    public static string Time(DateTimeOffset t, string layout)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < layout.Length;)
        {
            var hit = Array.Find(Layout, m => layout.AsSpan(i).StartsWith(m.Go, StringComparison.Ordinal));
            if (hit.Go is null) { sb.Append(layout[i++]); continue; }
            sb.Append(Element(t, hit));
            i += hit.Go.Length;
        }
        return sb.ToString();
    }

    private static string Element(DateTimeOffset t, (string Go, string Net) e) =>
        e.Go == "Z07:00" && t.Offset == TimeSpan.Zero ? "Z" : t.ToString(e.Net.Length == 1 ? "%" + e.Net : e.Net, CultureInfo.InvariantCulture);
}
