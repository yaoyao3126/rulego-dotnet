using System.Globalization;
using System.Collections;
namespace RuleGo.Tests.Golden;

/// <summary>
/// Maps.Decode against Go's maps.Map2Struct (mapstructure weak decoding), replayed from maps.json, which
/// generator/maps.go.txt produced: every target field type decoding every named value, the result or "failed".
/// Go's int is 64-bit, so it maps to long here. Durations compare at TimeSpan's 100ns resolution. Where Go wraps an
/// out-of-range integer silently, .NET fails instead: a deliberate difference.
/// </summary>
public class MapsTests
{
    private static readonly List<object?> Oracle = (List<object?>)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "maps.json")))!;

    public sealed class Inner
    {
        public int X { get; set; }
        public string Y { get; set; } = "";
    }

    /// <summary>The generator's struct T.</summary>
    public sealed class Target
    {
        public string S { get; set; } = "";
        public bool B { get; set; }
        public long I { get; set; }
        public sbyte I8 { get; set; }
        public ulong U { get; set; }
        public double F { get; set; }
        public float F4 { get; set; }
        public TimeSpan D { get; set; }
        public Dictionary<string, string>? Ms { get; set; }
        public Dict? Ma { get; set; }
        public List<string>? Ls { get; set; }
        public List<long>? Li { get; set; }
        public byte[]? By { get; set; }
        public Inner N { get; set; } = new();
        public object? A { get; set; }
    }

    /// <summary>The generator's values(), typed as configuration arrives from JSON.</summary>
    private static readonly Dict Values = new()
    {
        ["s_empty"] = "", ["s_1"] = "1", ["s_0"] = "0", ["s_true"] = "true", ["s_T"] = "T", ["s_abc"] = "abc", ["s_hex"] = "0x10", ["s_f"] = "1.5",
        ["s_neg"] = "-3", ["s_dur"] = "1m30s", ["i3"] = 3L, ["i0"] = 0L, ["ineg"] = -2L, ["i300"] = 300L, ["ibig"] = 1L << 40, ["f27"] = 2.7, ["f0"] = 0.0,
        ["fneg"] = -1.5, ["bt"] = true, ["bf"] = false, ["l0"] = new List<object?>(), ["l1"] = new List<object?> { 1L },
        ["l2"] = new List<object?> { "a", "b" }, ["m0"] = new Dict(), ["m1"] = new Dict { ["x"] = "7", ["y"] = 8L }, ["m2"] = new Dict { ["k"] = 1L },
    };

    /// <summary>Go wraps these (300 into int8 is 44, -1.5 into uint is the maximum); .NET reports the overflow.</summary>
    private static readonly HashSet<(string, string)> DeliberateOverflow =
        [("i8", "i300"), ("i8", "ibig"), ("u", "ineg"), ("u", "fneg"), ("by", "ineg"), ("by", "i300"), ("by", "ibig"), ("by", "fneg")];

    public static TheoryData<int> Cases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < Oracle.Count; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DecodeMatchesGo(int index)
    {
        var c = (Dict)Oracle[index]!;
        var (field, name) = ((string)c["f"]!, (string)c["v"]!);
        var target = new Target();
        var input = new Dict { [field] = Values[name] };
        if (c.ContainsKey("err") || DeliberateOverflow.Contains((field, name)))
        {
            Assert.ThrowsAny<RuleGoException>(() => Maps.Decode(input, target));
            return;
        }
        Maps.Decode(input, target);
        var prop = typeof(Target).GetProperties().Single(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
        var expected = c.GetValueOrDefault("out");
        if (field == "d") expected = TimeSpan.FromTicks((long)((double)expected! / 100));
        Assert.Equal(Canon(expected), Canon(prop.GetValue(target)));
    }

    /// <summary>One spelling for equal values on both sides: numbers as doubles, durations in nanoseconds, bytes as
    /// base64 (Go's JSON), the nested struct as a map, map keys sorted.</summary>
    private static string Canon(object? v) => v switch
    {
        null => "null",
        string s => GoJson.Serialize(s),
        bool b => b ? "true" : "false",
        TimeSpan t => Canon(t.Ticks * 100L),
        float f => Canon(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)),
        byte[] bytes => Canon(Convert.ToBase64String(bytes)),
        Inner n => Canon(new Dict { ["x"] = (long)n.X, ["y"] = n.Y }),
        IDictionary m => "{" + string.Join(',', m.Keys.Cast<object>().Select(k => k.ToString()!).Order(StringComparer.Ordinal).Select(k => $"{k}:{Canon(m[k])}")) + "}",
        IEnumerable l => "[" + string.Join(',', l.Cast<object?>().Select(Canon)) + "]",
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
    };
}
