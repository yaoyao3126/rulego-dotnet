using RuleGo.Components;
namespace RuleGo.Tests.Golden;

/// <summary>
/// Replays what the Go component tests did. components.json was recorded while Go's own test suite ran
/// (generator/recorder.go.txt), so each case is a Go test's input with the output Go produced.
/// </summary>
public partial class ComponentReplayTests
{
    static ComponentReplayTests()
    {
        void Reg(string name, Func<IRuleContext, RuleMsg, Task> f) => Components.Action.FunctionsNode.Functions.Register(name, async ValueTask (c, m) => await f(c, m));
        Task Set(IRuleContext c, RuleMsg m, string data, string type = DataTypes.Json) { m.DataType = type; m.SetData(data); return c.TellSuccess(m); }
        Task Count(IRuleContext c, RuleMsg m, bool breaks)
        {
            int.TryParse(m.Metadata.GetValue("count"), out var n);
            m.Metadata.PutValue("count", $"{++n}");
            m.SetData($"{n}");
            if (breaks && n == 2) m.Metadata.PutValue("_break", "1");
            return c.TellSuccess(m);
        }
        Reg("add", (c, m) => { m.Metadata.PutValue("addFrom", "addFunction"); return c.TellNext(m, "fromAdd"); });
        Reg("echo", (c, m) => c.TellSuccess(m));
        Reg("testDef", (c, m) => c.TellSuccess(m));
        Reg("testParams", (c, m) => c.TellSuccess(m));
        Reg("groupActionTest1", (c, m) =>
        {
            // Go registers two different functions under this name in two test files.
            if (m.Metadata.GetValue("_loopIndex") is not { Length: > 0 } index) { m.Metadata.PutValue("test1", "2024-01-01 00:00:00"); m.SetData("""{"addValue":"addFromTest1"}"""); return c.TellSuccess(m); }
            m.Metadata.PutValue("add" + index, "value" + index);
            if (m.Metadata.GetValue("mode") == "2") m.SetData(index);
            return c.TellSuccess(m);
        });
        Reg("groupActionTest2", (c, m) => { m.Metadata.PutValue("test2", "2024-01-01 00:00:00"); m.SetData("""{"addValue":"addFromTest2"}"""); return c.TellSuccess(m); });
        Reg("groupActionTestFailure", async (c, m) => { await Task.Delay(100); await c.TellFailure(m, new RuleGoException("test error")); });
        Reg("groupActionTestJson1", (c, m) => Set(c, m, """{"a": 1, "b": 2}"""));
        Reg("groupActionTestJson2", (c, m) => Set(c, m, """{"c": 3}"""));
        Reg("groupActionTestText", (c, m) => Set(c, m, "not json", DataTypes.Text));
        Reg("testConcurrentSuccess", async (c, m) => { await Task.Delay(1); await c.TellSuccess(m); });
        Reg("testConcurrentFailure", async (c, m) => { await Task.Delay(2); await c.TellFailure(m, new RuleGoException("test failure")); });
        Reg("whileLoopTest", (c, m) => Count(c, m, false));
        Reg("breakLoopTest", (c, m) => Count(c, m, true));
        Reg("errorLoopTest", (c, m) => c.TellFailure(m, new RuleGoException("test error")));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\d{4}-\d\d-\d\d [0-9:]+[^""]*|""timestamp"":\d{13}")]
    private static partial System.Text.RegularExpressions.Regex Clock { get; }

    private static readonly Dict Data = (Dict)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "components.json")))!;
    private static IEnumerable<Dict> Items(string section) => ((List<object?>)Data[section]!).Cast<Dict>();
    private static string S(Dict d, string k) => d.GetValueOrDefault(k) as string ?? "";
    private static Dictionary<string, INode> Prototypes { get; } = new(RuleEngine.NewConfig().ComponentsRegistry!.GetComponents()) { ["markNode"] = new MarkNode() };

    private sealed class MarkNode : NodeBase
    {
        public override string Type => "markNode";
        public override INode New() => new MarkNode();
        protected override void OnMsg(IRuleContext ctx, RuleMsg msg) { msg.Metadata.PutValue("touched", msg.Metadata.GetValue("touched") + "X"); ctx.TellSuccess(msg); }
    }

    /// <summary>Key order is not significant, and Go tests ran from their package directory.</summary>
    private static object? Norm(object? v) => v switch
    {
        Dict d => new Dict(d.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Norm(p.Value)))),
        List<object?> l => l.ConvertAll(Norm),
        string s when s.StartsWith("file:../../testdata/", StringComparison.Ordinal) => "file:" + T.Data(s["file:../../testdata/".Length..]),
        _ => v,
    };
    private static string Json(object? v) => GoJson.Serialize(Norm(GoJson.Parse(GoJson.Serialize(v))));

    private static Config ConfigOf(Dict cfg)
    {
        var c = RuleEngine.NewConfig(x => x.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(Cast.ToInt64(cfg["scriptMaxMs"])));
        foreach (var (k, v) in cfg.GetValueOrDefault("props") as Dict ?? []) c.Properties[k] = Str.ToString(v);
        if (cfg["cache"] is true) c.Cache ??= new MemoryCache(TimeSpan.FromMinutes(5));
        return c;
    }

    private static INode? Create(Dict? d, out string? err)
    {
        err = null;
        if (d is null || d.GetValueOrDefault("bad") is not null) return null;
        if (d.TryGetValue("uninit", out var t)) return Prototypes[(string)t!].New();
        var node = Prototypes[S(d, "type")].New();
        try { node.Init(ConfigOf((Dict)d["cfg"]!), d.GetValueOrDefault("conf") is Dict c ? new Configuration((Dict)Norm(c)!) : []); }
        catch (Exception e) { err = e.Message; }
        return node;
    }

    [Fact]
    public void Inits()
    {
        var diffs = new List<string>();
        foreach (var g in Items("inits"))
        {
            // The key file lived in a Go test's temporary directory.
            if (g.GetValueOrDefault("conf") is Dict { } kc && S(kc, "certKeyFile").StartsWith("/tmp/Test", StringComparison.Ordinal) && g["err"] is null) continue;
            var node = Create(g, out var err);
            if (node is null) continue;
            var label = $"{S(g, "test")} {S(g, "type")} {GoJson.Serialize(g.GetValueOrDefault("conf"))}";
            if ((err is null) != (g["err"] is null)) { diffs.Add($"{label}\n   go : {g["err"]}\n   net: {err}"); node.Destroy(); continue; }
            if (err is null && g.GetValueOrDefault("after") is Dict after)
            {
                var fields = Forms.GetComponentForm(node).Fields ?? [];
                foreach (var (k, want) in after)
                {
                    var got = Json(fields.FirstOrDefault(f => f.Name == k)?.DefaultValue);
                    if (got != Json(want)) diffs.Add($"{label}\n   {k} go : {Json(want)}\n   {k} net: {got}");
                }
            }
            node.Destroy();
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count} differences:\n{string.Join('\n', diffs)}");
    }

    private static string Event(string rel, object? err, string type, string dataType, string? data, object? md) =>
        $"{rel}|{(err is null ? "" : "err")}|{type}|{dataType}|{Canonical(data)}|{Clock.Replace(Json(md), "")}";

    private static string Canonical(string? data)
    {
        data = (data ?? "").ReplaceLineEndings("\n").TrimEnd();
        try
        {
            var v = GoJson.Parse(data);
            // Group results arrive in scheduling order, and Go's mock context races on the node id.
            if (v is List<object?> l && l.OfType<Dict>().Any(d => d.ContainsKey("nodeId")))
            {
                foreach (var d in l.OfType<Dict>()) d.Remove("nodeId");
                return Clock.Replace(GoJson.Serialize(l.Select(Json).Order(StringComparer.Ordinal).ToList()), "");
            }
            return Clock.Replace(GoJson.Serialize(v), "");
        }
        catch (RuleGoException) { return Clock.Replace(data, ""); }
    }

    private static async Task<string?> Replay(Dict run)
    {
        var children = new Dictionary<string, INode>();
        foreach (var (k, v) in (Dict)run["children"]!) if (Create(v as Dict, out _) is { } n) children[k] = n;
        var nodes = new Dictionary<string, INode>();
        foreach (var (k, v) in (Dict)run["nodes"]!)
        {
            if (Create(v as Dict, out _) is not { } n) return null;
            nodes[k] = n;
        }
        var want = ((List<object?>)run["events"]!).Cast<Dict>().Select(e => Event(S(e, "rel"), e["err"], S(e, "type"), S(e, "dataType"), e.GetValueOrDefault("b64") is string b ? b : e["data"] as string, e["md"] ?? new Dict())).Order(StringComparer.Ordinal).ToList();
        // Go's mock lets a flow's callback re-enter itself, repeating one event a few times.
        if (((Dict)run["nodes"]!).Values.OfType<Dict>().Any(n => S(n, "type") == "flow")) want = [.. want.Distinct()];
        var got = new List<string>();
        var ctx = new MockRuleContext(ConfigOf((Dict)run["cfg"]!), (m, r, e) => { var s = Event(r, e, m.Type, m.DataType, m.DataType == DataTypes.Binary ? Convert.ToBase64String(m.GetBytes()) : m.GetData(), m.Metadata.Values()); lock (got) got.Add(s); }, children, nodes.Values.FirstOrDefault());
        var start = Environment.TickCount64;
        foreach (var m in ((List<object?>)run["msgs"]!).Cast<Dict>())
        {
            var wait = Cast.ToInt64(m["at"]) - (Environment.TickCount64 - start);
            if (wait > 0) await Task.Delay((int)wait);
            var msg = RuleMsg.New(Cast.ToInt64(m["ts"]), S(m, "type"), S(m, "dataType"), Metadata.From((m["md"] as Dict ?? []).Select(p => KeyValuePair.Create(p.Key, Str.ToString(p.Value)))), S(m, "data"));
            msg.Id = S(m, "id");
            if (m.GetValueOrDefault("b64") is string raw) msg.SetBytes(Convert.FromBase64String(raw));
            _ = Task.Run(async () => await nodes[S(m, "node")].OnMsgAsync(ctx, msg));
        }
        var end = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < end) { lock (got) if (got.Count >= want.Count) break; await Task.Delay(5); }
        await Task.Delay(want.Count == 0 ? 100 : 10);
        lock (got) got.Sort(StringComparer.Ordinal);
        // Which losing branches finished in time is up to the scheduler; Go asserts only the outcome.
        if (S(run, "test").Contains("ConcurrencySafety"))
        {
            static string Outcome(string e) => e[..e.IndexOf('|')];
            (want, got) = (want.ConvertAll(Outcome), got.ConvertAll(Outcome));
        }
        return got.SequenceEqual(want) ? null : $"{S(run, "test")} {GoJson.Serialize(((Dict)run["nodes"]!).Values.First())}\n  msgs: {GoJson.Serialize(run["msgs"])}\n   go : {string.Join("\n        ", want)}\n   net: {string.Join("\n        ", got)}";
    }

    /// <summary>Leaves out runs whose Go output depends on the machine, map order or a 30 s sleep.</summary>
    private static bool Deterministic(Dict run)
    {
        var node = ((Dict)run["nodes"]!).Values.OfType<Dict>().First();
        var conf = node.GetValueOrDefault("conf") as Dict ?? [];
        return (S(node, "type"), S(conf, "cmd"), S(conf, "range")) switch
        {
            ("exec", "ls" or "sleep" or "dir" or "pwd", _) => false,
            // echo and date are shell built-ins on Windows; Go's test cannot run them there either.
            ("exec", "echo" or "date", _) when OperatingSystem.IsWindows() => false,
            ("for", _, "") when GoJson.Serialize(run["msgs"]).Contains("rangeObject") => false,
            _ => true,
        };
    }

    [Fact]
    public async Task Runs()
    {
        var results = await Task.WhenAll(Items("runs").Where(Deterministic).Select(Replay));
        var diffs = results.OfType<string>().ToList();
        Assert.True(diffs.Count == 0, $"{diffs.Count} of {results.Length} differ:\n{string.Join('\n', diffs)}");
    }
}
