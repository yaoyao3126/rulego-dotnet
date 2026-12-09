using System.Collections;
namespace RuleGo.Utils;

/// <summary>expr-lang's runtime semantics: numbers, comparison, equality, membership, member access, slicing, calls.</summary>
internal static class ExprRuntime
{
    private static readonly Dictionary<Type, string> ScalarNames = new()
    {
        [typeof(bool)] = "bool", [typeof(string)] = "string", [typeof(long)] = "int", [typeof(int)] = "int", [typeof(double)] = "float64", [typeof(long[])] = "[]int",
    };

    /// <summary>The Go type name expr-lang reports in errors.</summary>
    public static string TypeName(object? v) => v switch
    {
        null => "nil",
        _ when ScalarNames.TryGetValue(v.GetType(), out var name) => name,
        IReadOnlyDictionary<string, string> => "map[string]string",
        IDictionary => "map[string]interface {}",
        IList => "[]interface {}",
        Delegate => "func",
        _ => v.GetType().Name,
    };
    private static string GoNil(object? v) => v is null ? "<nil>" : TypeName(v);

    public static bool IsInt(object? v) => v is long or int or short or byte or sbyte or ushort or uint or ulong;
    public static bool IsNumber(object? v) => IsInt(v) || v is double or float or decimal;
    private static long L(object? v) => Convert.ToInt64(v, CultureInfo.InvariantCulture);

    public static double ToFloat(object? v) => IsNumber(v) ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : throw new RuleGoException($"invalid operation: float({GoNil(v)})");
    public static long ToInt(object? v) => IsInt(v) ? L(v) : IsNumber(v) ? (long)Convert.ToDouble(v, CultureInfo.InvariantCulture) : throw new RuleGoException($"invalid operation: int({GoNil(v)})");

    public static object Negate(object? v) => IsInt(v) ? (object)-L(v) : IsNumber(v) ? -ToFloat(v) : throw new RuleGoException($"invalid operation: - {GoNil(v)}");

    /// <summary>+ - * % on ints (wrapping, like Go), + - * on floats, + on strings, and time arithmetic.</summary>
    public static object? Arith(object? a, object? b, string op)
    {
        if (IsInt(a) && IsInt(b)) return IntArith(L(a), L(b), op);
        if (op != "%" && IsNumber(a) && IsNumber(b)) return FloatArith(ToFloat(a), ToFloat(b), op);
        return TextOrTimeArith(a, b, op) ?? throw new RuleGoException($"invalid operation: {GoNil(a)} {op} {GoNil(b)}");
    }

    private static long IntArith(long x, long y, string op) => op switch
    {
        "+" => unchecked(x + y),
        "-" => unchecked(x - y),
        "*" => unchecked(x * y),
        _ => y == 0 ? throw new RuleGoException("integer divide by zero") : x % y,
    };

    private static double FloatArith(double x, double y, string op) => op switch { "+" => x + y, "-" => x - y, _ => x * y };

    private static object? TextOrTimeArith(object? a, object? b, string op) => (a, b, op) switch
    {
        (string s, string t, "+") => s + t,
        (DateTimeOffset d, TimeSpan ts, "+") => d + ts,
        (DateTimeOffset d, TimeSpan ts, "-") => d - ts,
        (DateTimeOffset x, DateTimeOffset y, "-") => x - y,
        (TimeSpan x, TimeSpan y, "+") => x + y,
        (TimeSpan x, TimeSpan y, "-") => x - y,
        _ => null,
    };

    public static int Compare(object? a, object? b, string op)
    {
        if (IsInt(a) && IsInt(b)) return L(a).CompareTo(L(b));
        if (IsNumber(a) && IsNumber(b)) return ToFloat(a).CompareTo(ToFloat(b));
        return (a, b) switch
        {
            (string s, string t) => string.CompareOrdinal(s, t),
            (DateTimeOffset x, DateTimeOffset y) => x.CompareTo(y),
            (TimeSpan x, TimeSpan y) => x.CompareTo(y),
            _ => throw new RuleGoException($"invalid operation: {GoNil(a)} {op} {GoNil(b)}"),
        };
    }

    /// <summary>== : numbers by value across int and float, maps and lists element by element, nil only to nil.</summary>
    public static bool Equal(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return ScalarEqual(a, b) ?? (a, b) switch
        {
            (IDictionary x, IDictionary y) => MapsEqual(x, y),
            (IList x, IList y) => ListsEqual(x, y),
            _ => a.Equals(b),
        };
    }

    /// <summary>Numbers by value, strings only to strings; null when neither side is a number or a string.</summary>
    private static bool? ScalarEqual(object a, object b)
    {
        if (IsInt(a) && IsInt(b)) return L(a) == L(b);
        if (IsNumber(a) && IsNumber(b)) return ToFloat(a) == ToFloat(b);
        if (a is string || b is string) return a is string s && b is string t && s == t;
        return null;
    }

    private static bool MapsEqual(IDictionary x, IDictionary y) =>
        x.Count == y.Count && x.Keys.Cast<object>().All(k => y.Contains(k) && Equal(x[k], y[k]));

    private static bool ListsEqual(IList x, IList y) => x.Count == y.Count && Enumerable.Range(0, x.Count).All(i => Equal(x[i], y[i]));

    public static long[] Range(object? a, object? b)
    {
        long lo = ToInt(a), hi = ToInt(b);
        if (hi < lo) return [];
        if (hi - lo + 1 > 1_000_000) throw new RuleGoException("memory budget exceeded");
        var r = new long[hi - lo + 1];
        for (var i = 0; i < r.Length; i++) r[i] = lo + i;
        return r;
    }

    public static bool In(object? needle, object? hay) => hay switch
    {
        null => false,
        IDictionary m => HasKey(m, needle),
        IReadOnlyDictionary<string, string> m => needle is string k && m.ContainsKey(k),
        IList l => l.Cast<object?>().Any(x => Equal(x, needle)),
        _ => throw new RuleGoException($"operator \"in\" not defined on {TypeName(hay)}"),
    };

    private static bool HasKey(IDictionary m, object? needle) => needle switch
    {
        string k => m.Contains(k),
        null => false,
        _ => throw new RuleGoException($"cannot use {TypeName(needle)} as key"),
    };

    /// <summary>a.b and a[b]: map keys, list and string positions (negative from the end), object properties.</summary>
    public static object? Fetch(object? from, object? key) => from switch
    {
        null => throw new RuleGoException($"cannot fetch {Str.ToString(key)} from <nil>"),
        IList l => l[Position(from, key, l.Count)],
        string s => (long)Encoding.UTF8.GetBytes(s)[Position(from, key, Encoding.UTF8.GetByteCount(s))],
        IDictionary or IReadOnlyDictionary<string, string> => MapFetch(from, key),
        _ => Property(from, key),
    };

    /// <summary>A missing key is nil, or "" in a map of strings; a key that is not a string is an error.</summary>
    private static object? MapFetch(object from, object? key)
    {
        if (from is IDictionary<string, object?> m) return key is string k ? m.TryGetValue(k, out var v) ? v : null : throw Bad(from, key);
        if (from is IReadOnlyDictionary<string, string> sm) return key is string k2 ? sm.GetValueOrDefault(k2, "") : throw Bad(from, key);
        var d = (IDictionary)from;
        return key is not null && d.Contains(key) ? d[key] : null;
    }

    private static int Position(object from, object? key, int length)
    {
        if (!IsNumber(key)) throw Bad(from, key);
        var i = ToInt(key);
        if (i < 0) i += length;
        return i >= 0 && i < length ? (int)i : throw new RuleGoException($"index out of range: {Str.ToString(key)} (array length is {length})");
    }

    private static object? Property(object from, object? key)
    {
        if (key is string name && !IsNumber(from) && from is not bool
            && JsonProps.Of(from.GetType()).FirstOrDefault(x => x.Name == name || x.Info.Name == name) is { } p) return p.Info.GetValue(from);
        throw Bad(from, key);
    }

    private static RuleGoException Bad(object from, object? key) => new($"cannot fetch {Str.ToString(key)} from {TypeName(from)}");

    public static object? Slice(object? v, object? from, object? to)
    {
        var len = v switch { string s => Encoding.UTF8.GetByteCount(s), IList l => l.Count, _ => throw new RuleGoException($"cannot slice {GoNil(v)}") };
        int Norm(object? x, int dflt)
        {
            if (x is null) return dflt;
            var i = ToInt(x);
            if (i < 0) i += len;
            return (int)Math.Clamp(i, 0, len);
        }
        int a = Norm(from, 0), b = Norm(to, len);
        if (a > b) a = b;
        return v switch
        {
            string s => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s)[a..b]),
            long[] arr => arr[a..b],
            IList l => l.Cast<object?>().Skip(a).Take(b - a).ToList(),
            _ => null,
        };
    }

    public static object? Invoke(object? f, List<ExprProgram.Eval> args, ExprProgram.Scope s, string name)
    {
        if (f is not Delegate d) throw new RuleGoException(f is null ? $"reflect: call of nil function {name}" : $"{name} is not callable");
        var ps = d.Method.GetParameters();
        var argv = args.ConvertAll(a => a(s));
        // Static lambdas compiled with a closure argument expose the same parameter list through Invoke.
        ps = d.GetType().GetMethod("Invoke")!.GetParameters();
        var variadic = ps.Length == 1 && ps[0].ParameterType == typeof(object?[]);
        if (!variadic && ps.Length != argv.Count) throw new RuleGoException($"invalid number of arguments for {name}: expected {ps.Length}, got {argv.Count}");
        object?[] call = variadic ? [argv.ToArray()] : [.. argv.Select((v, i) => Maps.ConvertTo(v, ps[i].ParameterType))];
        try { return d.DynamicInvoke(call); }
        catch (System.Reflection.TargetInvocationException e) { throw e.InnerException as RuleGoException ?? new RuleGoException(e.InnerException!.Message, e.InnerException); }
    }

    public static object? InvokeMember(object? v, string name, List<ExprProgram.Eval> args, ExprProgram.Scope s)
    {
        if (v is DateTimeOffset or TimeSpan) return ExprBuiltins.TimeMethod(v, name, args.ConvertAll(a => a(s)));
        return Invoke(Fetch(v, name), args, s, name);
    }
}
