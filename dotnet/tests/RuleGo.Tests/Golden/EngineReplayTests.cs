using System.Text.RegularExpressions;
namespace RuleGo.Tests.Golden;

/// <summary>
/// Replays the chains and messages Go's engine, flow and integration tests ran, comparing every end event.
/// engine.json was recorded from Go (generator/engine_rec.go.txt).
/// </summary>
public partial class EngineReplayTests
{
    static EngineReplayTests()
    {
        // In Go these only sleep before succeeding; the timing is covered by the lifecycle tests.
        foreach (var name in (string[])["slowProcess", "fastProcess", "quickProcess", "syncSlowProcess", "reloadTestProcess", "superSlowProcess", "testBackpressureFunc", "doSleep", "doSuccess", "counterTest"])
            Components.Action.FunctionsNode.Functions.Register(name, (c, m) => { c.TellSuccess(m); });
        void Reg(string name, Action<IRuleContext, RuleMsg> f) => Components.Action.FunctionsNode.Functions.Register(name, f);
        void Process(string name, string key, Action<IRuleContext, RuleMsg> tell) => Reg(name, (c, m) => { m.Metadata.PutValue(key + "Processed", "true"); tell(c, m); });
        Reg("tellNextRelationTypeEmpty", (c, m) => { m.Metadata.PutValue("aa", "aa"); m.Metadata.PutValue("bb", "bb"); c.TellNext(m); });
        Reg("modifyMetadata", (c, m) => { m.Metadata.PutValue("aa", "aa"); m.Metadata.PutValue("bb", "bb"); c.TellSuccess(m); });
        Reg("panicFn", (_, _) => throw new InvalidOperationException("boom"));
        Reg("doEnd", (c, m) => { if (m.Metadata.GetValue("productType") == "test01") c.TellNext(m, "True"); else c.DoOnEnd(m, null, "False"); });
        Process("processTemperature", "temp", (c, m) => { m.Metadata.PutValue("processNode", "temperature"); c.TellSuccess(m); });
        Process("processHumidity", "humidity", (c, m) => { m.Metadata.PutValue("processNode", "humidity"); c.TellSuccess(m); });
        Components.Action.FunctionsNode.Functions.Register("processPressure", async ValueTask (c, m) =>
        {
            m.Metadata.PutValue("pressureProcessed", "true");
            m.Metadata.PutValue("processNode", "pressure");
            await Task.Delay(10);
            await c.TellFailure(m, new RuleGoException("pressure sensor failed"));
        });
        Components.Action.FunctionsNode.Functions.Register("doErr", (c, m) => { c.TellFailure(m, new RuleGoException("error")); });
        Components.Action.FunctionsNode.Functions.Register("contextCheck", (c, m) => { m.Metadata.PutValue("context_preserved", "true"); c.TellSuccess(m); });
    }

    private static readonly Dict Data = (Dict)GoJson.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Golden", "engine.json")))!;
    private static IEnumerable<Dict> Items(string section) => ((List<object?>)Data[section]!).Cast<Dict>();
    private static string S(Dict d, string k) => d.GetValueOrDefault(k) as string ?? "";

    [GeneratedRegex(@"\((<eval>:)?\d+:\d+(\(\d+\))?\)|""randomValue"":\d+|\d{4}-\d\d-\d\d[T ][0-9:]+[^""]*|(?<!\d)1[67]\d{11}(?!\d)|0\.\d{8,}(e-\d+)?|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f-]{22}")]
    private static partial Regex Volatile { get; }

    private static Config ConfigOf(Dict c) => RuleEngine.NewConfig(x =>
    {
        x.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(Cast.ToInt64(c["scriptMaxMs"]));
        x.AllowCycle = c["allowCycle"] is true;
        x.MsgMaxHops = Cast.ToInt64(c["maxHops"]);
        x.OnEndWithFailure = c["onEndWithFailure"] is true;
        x.SecretKey = S(c, "secret");
        x.Logger = null;
        x.EndpointEnabled = false;
        if (c["pool"] is true) x.Pool = new WorkerPool();
        foreach (var (k, v) in c.GetValueOrDefault("props") as Dict ?? []) x.Properties[k] = Str.ToString(v);
        var registry = new RuleComponentRegistry();
        foreach (var n in RuleComponentRegistry.Default.GetComponents().Values) registry.Register(n);
        // Other tests may already have put these in the default registry.
        foreach (var n in (INode[])[new UpperNode(), new TimeNode()]) if (!registry.GetComponents().ContainsKey(n.Type)) registry.Register(n);
        x.ComponentsRegistry = registry;
    });

    private static RuleMsg MsgOf(Dict m)
    {
        var msg = RuleMsg.New(Cast.ToInt64(m["ts"]), S(m, "type"), S(m, "dataType"), Metadata.From((m["md"] as Dict ?? []).Select(p => KeyValuePair.Create(p.Key, Str.ToString(p.Value)))), S(m, "data"));
        if (m.GetValueOrDefault("b64") is string raw) msg.SetBytes(Convert.FromBase64String(raw));
        msg.Id = S(m, "id");
        return msg;
    }

    private static object? Walk(object? v) => v switch
    {
        Dict d => new Dict(d.Where(p => p.Key is not ("ts" or "id")).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Walk(p.Value)))),
        List<object?> l => l.ConvertAll(Walk) is var w && w.Count > 0 && w.TrueForAll(x => x is Dict d && d.ContainsKey("nodeId")) ? [.. w.OrderBy(x => GoJson.Serialize(x), StringComparer.Ordinal)] : w,
        string t when t.Length > 1 && t[0] is '{' or '[' && GoJson.TryParse(t, out var inner) => Walk(inner),
        _ => v,
    };

    private static string Event(string rel, bool err, string type, string dataType, string data, object? md) =>
        Volatile.Replace($"{rel}|{(err ? "err" : "")}|{type}|{dataType}|{(GoJson.TryParse(data, out var v) ? GoJson.Serialize(Walk(v)) : data)}|{GoJson.Serialize(Walk(GoJson.Parse(GoJson.Serialize(md))))}", "~");

    [Fact]
    public void ChainsLoadOrFailLikeGo()
    {
        var diffs = new List<string>();
        foreach (var g in Items("news"))
        {
            string? err = null;
            try { _ = new RuleEnginePool().New("n", S(g, "dsl"), Options.WithConfig(ConfigOf((Dict)g["cfg"]!))).StopAsync(); }
            catch (Exception e) { err = e.Message; }
            if ((err is null) != (g["err"] is null)) diffs.Add($"{S(g, "test")} go: {g["err"]} net: {err}\n   {S(g, "dsl").ReplaceLineEndings(" ")}");
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count} differences:\n{string.Join('\n', diffs)}");
    }

    private static async Task<string?> Replay(Dict run)
    {
        var want = ((List<object?>)run["ends"]!).Cast<Dict>().Select(e => Event(S(e, "rel"), e["err"] is not null, S(e, "type"), S(e, "dataType"), e.GetValueOrDefault("b64") as string ?? S(e, "data"), e["md"] ?? new Dict())).Order(StringComparer.Ordinal).ToList();
        var got = new List<string>();
        var completed = 0;
        var pool = new RuleEnginePool();
        var config = ConfigOf((Dict)run["cfg"]!);
        try
        {
            foreach (var (id, dsl) in (Dict)run["pool"]!) if (id != S(run, "engine")) pool.New(id, (string)dsl!, Options.WithConfig(config));
            var engine = pool.New(S(run, "engine"), S(run, "dsl"), Options.WithConfig(config));
            List<RuleContextOption> opts =
            [
                Options.OnEnd((_, m, e, r) => { var s = Event(r, e is not null, m.Type, m.DataType, m.DataType == DataTypes.Binary ? Convert.ToBase64String(m.GetBytes()) : m.GetData(), m.Metadata.Values()); lock (got) got.Add(s); }),
                Options.OnAllNodeCompleted(() => Interlocked.Increment(ref completed)),
            ];
            var start = (run["start"] as List<object?> ?? []).Cast<Dict>().Select(d => new NodeRequest(S(d, "node"), (d["rel"] as List<object?>)?.Cast<string>().ToArray(), d.GetValueOrDefault("msg") is Dict m ? MsgOf(m) : null)).ToArray();
            if (start.Length > 0) opts.Add(c => c.SetExecuteNodes(start));
            if (run["skip"] is true) opts.Add(Options.SkipTellNext());
            var task = engine.OnMsgAndWaitAsync(MsgOf((Dict)run["msg"]!), [.. opts]);
            if (await Task.WhenAny(task, Task.Delay(9000)) != task) lock (got) got.Add("TIMEOUT");
            await Task.Delay(20);
        }
        catch (Exception e) { got.Add("EXCEPTION " + e.Message); }
        List<string> have;
        lock (got) have = [.. got.Order(StringComparer.Ordinal)];
        // With more than one winner possible, which branch results made it into the group is timing.
        if (S(run, "test").StartsWith("engine.TestGroupActionNodeIntegration.func6", StringComparison.Ordinal))
        {
            static string Outcome(string e) => string.Join('|', e.Split('|')[..3]);
            (want, have) = (want.ConvertAll(Outcome), have.ConvertAll(Outcome));
        }
        var wantAll = Cast.ToInt64(run["all"]);
        if (have.SequenceEqual(want) && completed == wantAll) return null;
        return $"{S(run, "test")} start={GoJson.Serialize(run["start"])}\n  msgs: {GoJson.Serialize(run["msg"])}\n  msgs: dsl {S(run, "dsl").ReplaceLineEndings("")}\n   go : all={wantAll} {string.Join("\n        ", want)}\n   net: all={completed} {string.Join("\n        ", have)}";
    }

    [Fact]
    public async Task RunsEndLikeGo()
    {
        var results = new List<string?>();
        // Recorded by a test that ran before these functions were registered.
        static bool Replayable(Dict r) => !GoJson.Serialize(r["ends"]).Contains("can not found the function");
        foreach (var batch in Items("runs").Where(Replayable).Chunk(24)) results.AddRange(await Task.WhenAll(batch.Select(Replay)));
        var diffs = results.OfType<string>().ToList();
        Assert.True(diffs.Count == 0, $"{diffs.Count} of {results.Count} differ:\n{string.Join('\n', diffs)}");
    }
}
