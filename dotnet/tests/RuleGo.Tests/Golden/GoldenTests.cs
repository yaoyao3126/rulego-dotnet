namespace RuleGo.Tests.Golden;

/// <summary>
/// Differential tests: expected values in golden.json were produced by running the Go implementation
/// (see generator/main.go.txt), so any divergence here is a behavioural difference from Go.
/// </summary>
public class GoldenTests
{
    private static readonly Dict Golden = (Dict)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "golden.json")))!;
    private static IEnumerable<Dict> Items(string section) => ((List<object?>)Golden[section]!).Cast<Dict>();

    private static Dict Env() => new()
    {
        ["msg"] = GoJson.Parse("""{"temperature":41.5,"count":3,"name":"ab","items":[1,2,3.5],"objs":[{"n":"x","v":2},{"n":"y","v":1}],"nested":{"a":{"b":"deep"}},"flag":true,"nul":null,"big":1e21,"small":0.0000001}"""),
        ["metadata"] = new Dictionary<string, string> { ["k"] = "v", ["num"] = "5" },
        ["id"] = "i1", ["ts"] = 1700000000000L, ["data"] = "raw", ["msgType"] = "T", ["dataType"] = "JSON",
        ["vars"] = new Dictionary<string, string> { ["x"] = "1" }, ["global"] = new Dictionary<string, string> { ["g"] = "h" },
    };

    private static void Compare(string section, Func<string, (string Out, bool Err, string? Extra)> run, string? extraKey = null)
    {
        var diffs = new List<string>();
        foreach (var g in Items(section))
        {
            var input = (string)g["in"]!;
            // Go compares the named DataType with an untyped string and always gets false; .NET compares by value.
            if (input == "dataType == 'JSON'") continue;
            var (o, err, extra) = run(input);
            var (wantOut, wantErr) = ((string)g["out"]!, (bool)g["err"]!);
            if (err != wantErr || (!err && o != wantOut) || (extraKey is not null && !err && extra != (string)(g.GetValueOrDefault(extraKey) ?? "")))
                diffs.Add($"{input}\n   go : err={wantErr} {wantOut} {g.GetValueOrDefault(extraKey ?? "")}\n   net: err={err} {o} {extra}");
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count} differences:\n{string.Join('\n', diffs)}");
    }

    [Fact]
    public void Expressions() => Compare("expr", s =>
    {
        try { return (Str.ToString(new ExprTemplate(s).Execute(Env())), false, null); }
        catch (RuleGoException e) { return (e.Message, true, null); }
    });

    [Fact]
    public void Templates() => Compare("template", s =>
    {
        try
        {
            var t = Template.Create(s);
            var extra = "";
            try { t.Execute(Env()); } catch (RuleGoException) { extra = "execErr"; }
            return (t.ExecuteAsString(Env()), false, extra);
        }
        catch (RuleGoException e) { return (e.Message, true, null); }
    }, "type");

    [Fact]
    public void Replace() => Compare("replace", s => (Template.Replace(s, Env()), false, null));

    [Fact]
    public void Json() => Compare("json", s =>
    {
        try { var v = GoJson.Parse(s); return (GoJson.Serialize(v), false, GoJson.Serialize(v, true)); }
        catch (RuleGoException e) { return (e.Message, true, null); }
    }, "type");

    [Fact]
    public async Task Chains()
    {
        using var noFunctions = new WithoutFunctions();
        var diffs = new List<string>();
        foreach (var g in Items("chains"))
        {
            var (file, type, data) = ((string)g["File"]!, (string)g["Type"]!, (string)g["Data"]!);
            var want = ((List<object?>?)g["Ends"] ?? []).Cast<string>().ToList();
            // Need test-only components or functions; EngineReplayTests covers them.
            if (file.StartsWith("test_context", StringComparison.Ordinal) || file.StartsWith("test_functions", StringComparison.Ordinal)) continue;
            var got = new List<string>();
            try
            {
                var e = new RuleEnginePool().New("g", T.Rule(file), Options.WithConfig(T.Config(c => { c.EndpointEnabled = false; c.Logger = null; })));
                var run = e.OnMsgAndWaitAsync(T.Msg(type, data, T.Md(("productType", "p1"))), Options.OnEnd((c, m, err, rel) =>
                {
                    lock (got) got.Add($"{c!.GetSelfId()}|{rel}|{m.Type}|{(err is not null ? "true" : "false")}|{m.GetData()}");
                }));
                if (await Task.WhenAny(run, Task.Delay(6000, TestContext.Current.CancellationToken)) != run) lock (got) got.Add("TIMEOUT");
            }
            catch (Exception) { got = ["ERR"]; }
            lock (got) got.Sort(StringComparer.Ordinal);
            // Nested ids and timestamps differ per run. Join results list branches in arrival order, which is nondeterministic in both implementations.
            static string Canon(string s)
            {
                var parts = s.Split('|', 5);
                if (parts.Length == 5 && GoJson.TryParse(parts[4], out var v)) parts[4] = GoJson.Serialize(Walk(v));
                return string.Join('|', parts);
            }
            static object? Walk(object? v) => v switch
            {
                Dict d => d.Where(p => p.Key is not ("ts" or "id")).ToDictionary(p => p.Key, p => Walk(p.Value)),
                List<object?> l => l.ConvertAll(Walk) is var w && w.Count > 0 && w.TrueForAll(x => x is Dict d && d.ContainsKey("nodeId"))
                    ? [.. w.OrderBy(x => GoJson.Serialize(x), StringComparer.Ordinal)] : w,
                string t when t.Length > 1 && t[0] is '{' or '[' && GoJson.TryParse(t, out var inner) => Walk(inner),
                _ => v,
            };
            if (!got.Select(Canon).Order().SequenceEqual(want.Select(Canon).Order())) diffs.Add($"{file} {type} {data}\n   go : {string.Join(" ;; ", want.Select(Canon))}\n   net: {string.Join(" ;; ", got.Select(Canon))}");
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count} differences:\n{string.Join('\n', diffs)}");
    }

    /// <summary>Go's results were recorded with no functions registered. Other tests leave theirs behind; this sets them aside until disposed.</summary>
    private sealed class WithoutFunctions : IDisposable
    {
        private static readonly Components.Action.FunctionsRegistry Registry = Components.Action.FunctionsNode.Functions;
        private readonly List<Components.Action.FunctionDef> _aside = Registry.List();
        public WithoutFunctions() { foreach (var f in _aside) Registry.UnRegister(f.Name); }
        public void Dispose() { foreach (var f in _aside) Registry.Register(f); }
    }

    /// <summary>Fields the port adds on purpose (docs/PROGRESS.md, deliberate differences); compared without them.</summary>
    private static readonly (string Type, string Field)[] DeliberateExtraFields = [("sendEmail", "insecureSkipVerify")];

    private static void CompareForms(string section, ComponentFormList forms)
    {
        var diffs = new List<string>();
        var mine = forms.Values.ToDictionary(f => f.Type, f => (Dict)GoJson.Parse(GoJson.Serialize(f))!);
        foreach (var (type, field) in DeliberateExtraFields)
        {
            if (!mine.TryGetValue(type, out var form)) continue;
            var fields = (List<object?>)form["fields"]!;
            Assert.Equal(1, fields.RemoveAll(f => f is Dict d && Equals(d["name"], field)));
        }
        foreach (var g in Items(section))
        {
            var type = (string)g["type"]!;
            if (!mine.TryGetValue(type, out var m)) { diffs.Add($"{type}: missing"); continue; }
            Diff(type, g, m, diffs);
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count} differences:\n{string.Join('\n', diffs)}");
    }

    private static void Diff(string path, object? a, object? b, List<string> diffs)
    {
        if (a is Dict x && b is Dict y)
            foreach (var k in x.Keys.Union(y.Keys))
            {
                if (!path.Contains('.', StringComparison.Ordinal) && k == "label") continue; // Go struct name vs .NET class name
                if (!x.TryGetValue(k, out var v)) { diffs.Add($"{path}.{k}: extra {GoJson.Serialize(y[k])}"); continue; }
                if (!y.TryGetValue(k, out var w)) { diffs.Add($"{path}.{k}: missing {GoJson.Serialize(v)}"); continue; }
                Diff($"{path}.{k}", v, w, diffs);
            }
        else if (a is List<object?> p && b is List<object?> q && p.Count == q.Count)
            for (var i = 0; i < p.Count; i++) Diff($"{path}[{i}]", p[i], q[i], diffs);
        else if (GoJson.Serialize(a) != GoJson.Serialize(b)) diffs.Add($"{path}: go={GoJson.Serialize(a)} net={GoJson.Serialize(b)}");
    }

    [Fact] public void ComponentForms() => CompareForms("forms", RuleComponentRegistry.Default.GetComponentForms());
    [Fact] public void EndpointForms() => CompareForms("endpointForms", RuleGo.Endpoints.EndpointRegistry.Default.GetComponentForms());
}
