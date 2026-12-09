namespace RuleGo.Tests.Golden;

/// <summary>
/// Go text/template: control flow, variables, pipelines, constants, trim markers, parse errors, and the built-ins
/// (printf, print, html, js, urlquery, len, index, slice, comparisons, and/or/not, truth,
/// value printing), replayed from gotemplate.json, which generator/gotemplate.go.txt produced by running Go.
/// Go's error wording is not compared, only that the template fails. The fmt section calls GoFmt.Sprintf directly
/// with the generator's named values.
/// </summary>
public class GoTemplateTests
{
    private static readonly Dict Oracle = (Dict)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "gotemplate.json")))!;

    /// <summary>The generator's data, with Go's int as long and float64 as double, as the template node sees them.</summary>
    private static Dict Data() => new()
    {
        ["s"] = "a<b>&'\"=", ["n"] = 3L, ["f"] = 1.5, ["l"] = new List<object?> { 1L, 2L, 3L }, ["m"] = new Dict { ["k"] = "v" },
        ["e"] = "", ["z"] = 0L, ["t"] = true, ["nil"] = null, ["big"] = 1e6, ["u"] = "é",
    };

    /// <summary>The generator's values(), typed as RuleGo holds them.</summary>
    private static readonly Dict Values = new()
    {
        ["i0"] = 0L, ["i5"] = 5L, ["ineg"] = -42L, ["imax"] = long.MaxValue, ["imin"] = long.MinValue, ["rune"] = 0x1F600L, ["bad"] = -1L, ["ctl"] = 7L,
        ["f15"] = 1.5, ["fneg"] = -2.25, ["nan"] = double.NaN, ["inf"] = double.PositiveInfinity, ["ninf"] = double.NegativeInfinity,
        ["tiny"] = 1e-7, ["huge"] = 1.234e25, ["f3"] = 3.0, ["f0"] = 0.0, ["pi"] = 3.14159265,
        ["s"] = "h\u00e9\n\"\u0001", ["e"] = "", ["bytes"] = "hi\0"u8.ToArray(), ["t"] = true, ["nil"] = null,
        ["list"] = new List<object?> { 1L, "a", null, 2.5 }, ["map"] = new Dict { ["b"] = 1L, ["a"] = "x" },
        ["smap"] = new Dictionary<string, string> { ["z"] = "1", ["y"] = "2" },
    };

    public static TheoryData<int> FmtCases()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < ((List<object?>)Oracle["fmt"]!).Count; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(FmtCases))]
    public void SprintfMatchesGo(int index)
    {
        var c = (Dict)((List<object?>)Oracle["fmt"]!)[index]!;
        var args = ((List<object?>?)c["args"] ?? []).Select(n => Values[(string)n!]).ToList();
        Assert.Equal((string)c["out"]!, GoFmt.Sprintf((string)c["f"]!, args));
    }

    public static TheoryData<string, int> Cases()
    {
        var data = new TheoryData<string, int>();
        foreach (var section in new[] { "printf", "builtins", "float", "control" })
            for (var i = 0; i < ((List<object?>)Oracle[section]!).Count; i++) data.Add(section, i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesGo(string section, int index)
    {
        var c = (Dict)((List<object?>)Oracle[section]!)[index]!;
        var template = (string)c["t"]!;
        object? data = section == "float" ? GoJson.Parse((string)c["d"]!) : Data();
        if (c.ContainsKey("err"))
        {
            Assert.ThrowsAny<RuleGoException>(() => GoTemplate.Parse(template, []).Execute(data));
            return;
        }
        Assert.Equal((string?)c.GetValueOrDefault("out") ?? "", GoTemplate.Parse(template, []).Execute(data));
    }
}
