using System.Collections;
using System.Globalization;
namespace RuleGo.Tests.Golden;

/// <summary>
/// Expressions against expr-lang v1.17.8 as RuleGo's Go side runs them, replayed from expr.json, which
/// generator/expr.go.txt produced. Scalars compare type and value (Go int is long, float64 is double); collections
/// compare by value; times and durations by Go's printed form. Errors compare as "failed or not".
/// </summary>
public class ExprTests
{
    private static readonly List<object?> Oracle = (List<object?>)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "expr.json")))!;

    /// <summary>The generator's env().</summary>
    private static Dict Env() => new()
    {
        ["s"] = "a<b>&'\"=", ["n"] = 3L, ["f"] = 1.5, ["l"] = new List<object?> { 1L, 2L, 3L }, ["m"] = new Dict { ["k"] = "v", ["n"] = 2L }, ["e"] = "",
        ["z"] = 0L, ["t"] = true, ["nil"] = null, ["u"] = "é", ["ls"] = new List<object?> { "b", "a", "c" },
        ["lm"] = new List<object?> { new Dict { ["a"] = 1L, ["b"] = "x" }, new Dict { ["a"] = 2L, ["b"] = "y" } },
        ["msg"] = new Dict { ["temperature"] = 41.5, ["name"] = "dev1", ["tags"] = new List<object?> { "x", "y" } }, ["neg"] = -7L, ["big"] = 9007199254740993L,
        ["fl"] = new List<object?> { 1.5, 2.5 }, ["ss"] = new Dictionary<string, string> { ["a"] = "b" },
    };

    public static TheoryData<int> Cases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < Oracle.Count; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesGo(int index)
    {
        var c = (Dict)Oracle[index]!;
        var source = (string)c["x"]!;
        if (c.ContainsKey("err"))
        {
            Assert.ThrowsAny<RuleGoException>(() => ExprProgram.Compile(source).Run(Env()));
            return;
        }
        var actual = ExprProgram.Compile(source).Run(Env());
        var goType = (string)c["t"]!;
        if (c.GetValueOrDefault("s") is string printed)
        {
            Assert.Equal(printed, Printed(actual));
            return;
        }
        if (goType is "int" or "float64" or "string" or "bool") Assert.Equal(goType, ScalarType(actual));
        Assert.Equal(Canon(c.GetValueOrDefault("v")), Canon(actual));
    }

    private static string ScalarType(object? v) => v switch
    {
        long or int => "int",
        double => "float64",
        string => "string",
        bool => "bool",
        _ => v?.GetType().Name ?? "<nil>",
    };

    /// <summary>Go's fmt.Sprint of a time.Time (date and clock; the zone name is the machine's) or a time.Duration.</summary>
    private static string Printed(object? v) => v switch
    {
        TimeSpan d => Str.GoDuration(d),
        DateTimeOffset t => t.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal),
        _ => GoFmt.V(v),
    };

    private static string Canon(object? v) => v switch
    {
        null => "null",
        string s => GoJson.Serialize(s),
        bool b => b ? "true" : "false",
        IDictionary m => "{" + string.Join(',', m.Keys.Cast<object>().Select(k => k.ToString()!).Order(StringComparer.Ordinal).Select(k => $"{k}:{Canon(m[k])}")) + "}",
        IEnumerable l => "[" + string.Join(',', l.Cast<object?>().Select(Canon)) + "]",
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
    };
}
