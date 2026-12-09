using System.Globalization;
namespace RuleGo.Tests.Golden;

/// <summary>
/// GoJson against Go's encoding/json with HTML escaping off (RuleGo's utils/json), time.ParseDuration and time.Time
/// JSON, replayed from gojson.json, which generator/gojson.go.txt produced. Go prefixes struct type names with their
/// package ("main.Inner"); .NET has no package, so the expected text drops it. Durations compare at TimeSpan's 100ns
/// resolution, and an out-of-range number is described by its value, not its source text ("1e+30", Go "1e30").
/// </summary>
public class GoJsonTests
{
    private static readonly Dict Oracle = (Dict)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "gojson.json")))!;

    public static TheoryData<int> Cases(string section) => [.. Enumerable.Range(0, ((List<object?>)Oracle[section]!).Count)];

    private static Dict Case(string section, int i) => (Dict)((List<object?>)Oracle[section]!)[i]!;

    public sealed class Inner
    {
        public int N { get; set; }
    }

    /// <summary>The generator's struct T.</summary>
    public sealed class T
    {
        public int A { get; set; }
        public string S { get; set; } = "";
        public bool B { get; set; }
        public double F { get; set; }
        public List<int>? L { get; set; }
        public Dictionary<string, int>? M { get; set; }
        public Inner I { get; set; } = new();
        public Inner? P { get; set; }
        public byte U8 { get; set; }
    }

    [Theory, MemberData(nameof(Cases), "roundtrip")]
    public void ParseThenSerialize_MatchesGo(int i)
    {
        var c = Case("roundtrip", i);
        var input = (string)c["in"]!;
        if (c.ContainsKey("err")) { Assert.Throws<RuleGoException>(() => GoJson.Parse(input)); return; }
        var v = GoJson.Parse(input);
        Assert.Equal(c["compact"], GoJson.Serialize(v));
        Assert.Equal(c["indent"], GoJson.Serialize(v, indent: true));
    }

    private static double ParseGoFloat(string s) => s switch
    {
        "NaN" => double.NaN,
        "+Inf" => double.PositiveInfinity,
        "-Inf" => double.NegativeInfinity,
        _ => double.Parse(s, CultureInfo.InvariantCulture),
    };

    [Theory, MemberData(nameof(Cases), "float")]
    public void Float_MatchesGo(int i)
    {
        var c = Case("float", i);
        var d = ParseGoFloat((string)c["in"]!);
        AssertWrites(c, "f64", "err64", d);
        if (c.ContainsKey("f32") || c.ContainsKey("err32")) AssertWrites(c, "f32", "err32", (float)d);
    }

    private static void AssertWrites(Dict c, string ok, string err, object value)
    {
        if (c.TryGetValue(err, out var message)) Assert.Equal(message, Assert.Throws<RuleGoException>(() => GoJson.Serialize(value)).Message);
        else Assert.Equal(c[ok], GoJson.Serialize(value));
    }

    [Theory, MemberData(nameof(Cases), "duration")]
    public void ParseDuration_MatchesGo(int i)
    {
        var c = Case("duration", i);
        var input = (string)c["in"]!;
        if (c.TryGetValue("err", out var err))
        {
            Assert.Equal(err, Assert.Throws<RuleGoException>(() => GoTime.ParseDuration(input)).Message);
            Assert.False(GoTime.TryParseDuration(input, out _));
            return;
        }
        var ns = Convert.ToInt64(c["ns"], CultureInfo.InvariantCulture);
        Assert.Equal((long)Math.Round(ns / 100.0, MidpointRounding.AwayFromZero), GoTime.ParseDuration(input).Ticks);
    }

    [Theory, MemberData(nameof(Cases), "time")]
    public void Time_MatchesGo(int i)
    {
        var c = Case("time", i);
        long sec = Convert.ToInt64(c["sec"], CultureInfo.InvariantCulture), nsec = Convert.ToInt64(c["nsec"], CultureInfo.InvariantCulture);
        var offset = TimeSpan.FromSeconds(Convert.ToInt64(c["off"], CultureInfo.InvariantCulture));
        var t = new DateTimeOffset(DateTime.UnixEpoch.AddTicks(sec * TimeSpan.TicksPerSecond + nsec / 100), TimeSpan.Zero).ToOffset(offset);
        Assert.Equal(c["json"], GoJson.Serialize(t));
    }

    [Theory, MemberData(nameof(Cases), "bind")]
    public void DeserializeStruct_MatchesGo(int i) => AssertBinds<T>(Case("bind", i));

    [Theory, MemberData(nameof(Cases), "bindList")]
    public void DeserializeList_MatchesGo(int i) => AssertBinds<List<int>>(Case("bindList", i));

    [Theory, MemberData(nameof(Cases), "bindMap")]
    public void DeserializeMap_MatchesGo(int i) => AssertBinds<Dictionary<string, List<int>>>(Case("bindMap", i));

    private static void AssertBinds<TValue>(Dict c)
    {
        var input = (string)c["in"]!;
        if (c.TryGetValue("err", out var err))
        {
            var expected = ((string)err!).Replace("main.", "", StringComparison.Ordinal).Replace("number 1e30", "number 1e+30", StringComparison.Ordinal);
            Assert.Equal(expected, Assert.Throws<RuleGoException>(() => GoJson.Deserialize<TValue>(input)).Message);
            return;
        }
        Assert.Equal(c["out"], GoJson.Serialize(GoJson.Deserialize<TValue>(input)));
    }
}
