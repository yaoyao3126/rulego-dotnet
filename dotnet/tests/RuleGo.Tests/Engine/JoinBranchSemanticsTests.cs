namespace RuleGo.Tests.Engine;

/// <summary>Port of engine/join_branch_semantics_test.go.</summary>
public class JoinBranchSemanticsTests
{
    internal sealed class Recorder
    {
        private readonly long _start = Environment.TickCount64;
        private readonly ConcurrentDictionary<string, long> _done = new();
        private readonly ConcurrentDictionary<string, string> _outs = new();
        public void OnComplete(IRuleContext ctx, RuleNodeRunLog log)
        {
            _done[log.Id] = Environment.TickCount64 - _start;
            if (log.OutMsg.GetData() is { Length: > 0 } d) _outs[log.Id] = d;
        }
        public long? Elapsed(string id) => _done.TryGetValue(id, out var v) ? v : null;
        public string Output(string id) => _outs.GetValueOrDefault(id, "");
        public Dict Merged(string id) => Assert.IsType<Dict>(GoJson.Parse(Output(id)));
    }

    private static async Task<Recorder> Run(string id, string dsl, int waitMs)
    {
        var rec = new Recorder();
        var e = T.New(id, dsl, T.Pooled());
        e.OnMsg(T.Msg("TEST_MSG_TYPE", """{"temperature":60}"""), Options.OnNodeCompleted(rec.OnComplete));
        await Task.Delay(waitMs);
        T.Del(id);
        return rec;
    }

    private const string Fork = """{"id":"fork","type":"fork","name":"fork"}""";
    private static string Join(string id, int timeout = 5, bool map = true) => $$$"""{"id":"{{{id}}}","type":"join","name":"{{{id}}}","configuration":{"mergeToMap":{{{(map ? "true" : "false")}}},"timeout":{{{timeout}}}}}""";
    private static string Delay(string id, int ms) => $$$"""{"id":"{{{id}}}","type":"delay","name":"{{{id}}}","configuration":{"delayMs":"{{{ms}}}"}}""";

    [Fact]
    public async Task JoinIgnoresBypassBranch()
    {
        var rec = await Run("join_bypass_test", T.Chain("join_bypass_test", [Fork, T.Js("A"), Delay("DLY", 1200), T.Js("B"), Join("J"), T.Js("tail")],
            T.Success(("fork", "A"), ("fork", "DLY"), ("A", "J"), ("DLY", "B"), ("J", "tail"))), 2000);
        Assert.True(rec.Elapsed("J") < 1000);
        Assert.Contains("A", rec.Merged("J"));
        Assert.DoesNotContain("B", rec.Merged("J"));
        Assert.NotNull(rec.Elapsed("tail"));
    }

    [Fact]
    public async Task JoinMultiLevelWaitsAllIncoming()
    {
        var rec = await Run("join_multi_level_test", T.Chain("join_multi_level_test",
            [Fork, T.Js("L"), T.Js("W"), T.Js("NF"), T.Js("N1"), T.Js("W2"), T.Js("C2"), Join("J1", 5, false), Delay("P", 800), T.Js("H"), Join("J2"), T.Js("out")],
            T.Success(("fork", "L"), ("fork", "W"), ("W", "NF"), ("W", "N1"), ("L", "J1"), ("NF", "J1"), ("J1", "P"), ("P", "H"), ("H", "J2"), ("N1", "W2"), ("W2", "C2"), ("C2", "J2"), ("J2", "out"))), 2500);
        Assert.True(rec.Elapsed("J1") < 1000);
        Assert.True(rec.Elapsed("J2") >= rec.Elapsed("H"));
        Assert.Contains("C2", rec.Merged("J2"));
        Assert.Contains("H", rec.Merged("J2"));
        Assert.NotNull(rec.Elapsed("out"));
    }

    [Theory, InlineData(60, "T1"), InlineData(30, "T2")]
    public async Task JoinConditionalBranchFallback(int temp, string expect)
    {
        var rec = new Recorder();
        var e = T.New("join_conditional_test", T.Chain("join_conditional_test",
            ["""{"id":"swich","type":"jsFilter","name":"f","configuration":{"jsScript":"return msg.temperature > 50;"}}""", T.Js("T1"), T.Js("T2"), Join("J"), T.Js("out")],
            [("swich", "T1", "True"), ("swich", "T2", "False"), ("T1", "J", "Success"), ("T2", "J", "Success"), ("J", "out", "Success")]), T.Pooled());
        e.OnMsg(T.Msg("TEST_MSG_TYPE", $$"""{"temperature":{{temp}}}"""), Options.OnNodeCompleted(rec.OnComplete));
        await T.Until(() => rec.Elapsed("out") is not null, 3000, "out");
        Assert.Equal([expect], rec.Merged("J").Keys);
        T.Del("join_conditional_test");
    }

    [Fact]
    public async Task JoinComplexTopologyWithFlowNodes()
    {
        T.New("join_flow_sub", T.Chain("join_flow_sub", [T.Js("node_3", "msg = '已运行' + metadata.fromNodeId;\nreturn {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType};")], []), T.Pooled());
        static string F(string id) => $$$"""{"id":"{{{id}}}","type":"flow","name":"{{{id}}}","configuration":{"extend":false,"targetId":"join_flow_sub"}}""";
        var rec = await Run("join_flow_topology_test", T.Chain("join_flow_topology_test",
            [Fork, F("laser"), F("flange"), F("ndt_flange"), F("ndt_2flange_1"), Join("J1", 5, false), F("pipe_welding"), Delay("slow", 800), F("2flange_welding"), F("ndt_2flange_2"),
             F("cnc_2flange"), F("ndt_pipe"), F("cnc_pipe"), F("holder"), Join("J2"), F("assembly")],
            T.Success(("fork", "laser"), ("fork", "flange"), ("flange", "ndt_flange"), ("flange", "ndt_2flange_1"), ("laser", "J1"), ("ndt_flange", "J1"), ("J1", "pipe_welding"),
                ("pipe_welding", "slow"), ("slow", "ndt_pipe"), ("ndt_pipe", "cnc_pipe"), ("cnc_pipe", "holder"), ("holder", "J2"), ("ndt_2flange_1", "2flange_welding"),
                ("2flange_welding", "ndt_2flange_2"), ("ndt_2flange_2", "cnc_2flange"), ("cnc_2flange", "J2"), ("J2", "assembly")), ",\"debugMode\":true"), 3000);
        foreach (var id in (string[])["laser", "flange", "ndt_flange", "ndt_2flange_1", "2flange_welding", "ndt_2flange_2", "cnc_2flange", "pipe_welding", "ndt_pipe", "cnc_pipe", "holder", "assembly", "J1", "J2"])
            Assert.True(rec.Elapsed(id) is not null, $"node {id} should run");
        Assert.Contains("cnc_2flange", rec.Merged("J2"));
        Assert.Contains("holder", rec.Merged("J2"));
        Assert.True(rec.Elapsed("assembly") >= rec.Elapsed("holder"));
        T.Del("join_flow_sub");
    }

    [Fact]
    public async Task JoinBypassSlowPredNotReleasedEarly()
    {
        var rec = await Run("join_bypass_slow_pred_test", T.Chain("join_bypass_slow_pred_test",
            [Fork, T.Js("A1"), T.Js("A2"), Join("J1", 5, false), T.Js("M"), Delay("Bd", 800), T.Js("B"), Join("J2"), T.Js("out")],
            T.Success(("fork", "A1"), ("fork", "A2"), ("fork", "Bd"), ("A1", "J1"), ("A2", "J1"), ("J1", "M"), ("M", "J2"), ("Bd", "B"), ("B", "J2"), ("J2", "out"))), 2000);
        Assert.True(rec.Elapsed("J2") >= 500);
        Assert.Contains("M", rec.Merged("J2"));
        Assert.Contains("B", rec.Merged("J2"));
        Assert.NotNull(rec.Elapsed("out"));
    }

    private static async Task<(List<Dict> Merged, long OutAt)> RunLoop(string id, string dsl)
    {
        var rec = await Run(id, dsl, 2000);
        Assert.True(rec.Elapsed("out") is not null, "out should run");
        return ([.. Assert.IsType<List<object?>>(GoJson.Parse(rec.Output("out"))).Select(x => Assert.IsType<Dict>(x))], rec.Elapsed("out")!.Value);
    }

    private const string Identity = "return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType};";
    private static string LoopJs(string id) => T.Js(id, $"msg='{id}'+metadata._loopItem; {Identity}");

    [Fact]
    public async Task ForLoopBodyJoinPerIteration()
    {
        var (merged, outAt) = await RunLoop("join_loop_body_test", T.Chain("join_loop_body_test",
            ["""{"id":"forNode","type":"for","name":"f","configuration":{"range":"1..3","do":"bodyFork","mode":1}}""", """{"id":"bodyFork","type":"fork"}""", LoopJs("bA"), LoopJs("bB"), Join("J_body"), T.Js("tail", Identity), T.Js("out", Identity)],
            T.Success(("bodyFork", "bA"), ("bodyFork", "bB"), ("bA", "J_body"), ("bB", "J_body"), ("J_body", "tail"), ("forNode", "out"))));
        Assert.Equal(3, merged.Count);
        Assert.Equal(3, merged.Select(m => $"{m["bA"]}|{m["bB"]}").Distinct().Count());
        Assert.True(outAt < 1500);
    }

    [Fact]
    public async Task ForLoopBodyJoinConditionalFallback()
    {
        var (merged, outAt) = await RunLoop("join_loop_cond_test", T.Chain("join_loop_cond_test",
            ["""{"id":"forNode","type":"for","name":"f","configuration":{"range":"1..3","do":"swich","mode":1}}""",
             """{"id":"swich","type":"jsFilter","name":"s","configuration":{"jsScript":"return Number(metadata._loopItem) % 2 == 1;"}}""", LoopJs("tA"), LoopJs("tB"), Join("J_body2"), T.Js("tail2", Identity), T.Js("out", Identity)],
            [("swich", "tA", "True"), ("swich", "tB", "False"), ("tA", "J_body2", "Success"), ("tB", "J_body2", "Success"), ("J_body2", "tail2", "Success"), ("forNode", "out", "Success")]));
        Assert.Equal(["tA1", "tB2", "tA3"], merged.Select(m => Assert.Single(m).Value));
        Assert.True(outAt < 1500);
    }

    private static string FourWay(string id) => T.Chain(id, [Fork, T.Js("b1"), T.Js("b2"), T.Js("b3"), T.Js("b4"), Join("J"), T.Js("tail", Identity)],
        T.Success(("fork", "b1"), ("fork", "b2"), ("fork", "b3"), ("fork", "b4"), ("b1", "J"), ("b2", "J"), ("b3", "J"), ("b4", "J"), ("J", "tail")));

    [Fact]
    public async Task JoinHighVolumeNoPartialMerge()
    {
        var e = T.New("join_high_volume_test", FourWay("join_high_volume_test"), T.Pooled());
        var bad = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 3125; i++)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                e.OnMsg(T.Msg("T", "{}"), Options.OnEnd((c, m, _, _) =>
                {
                    if (c!.GetSelfId() != "tail") return;
                    var d = m.GetData();
                    if (!new[] { "b1", "b2", "b3", "b4" }.All(k => d.Contains($"\"{k}\":\"{k}\""))) Interlocked.Increment(ref bad);
                    done.TrySetResult();
                }));
                await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        })));
        Assert.Equal(0, bad);
        T.Del("join_high_volume_test");
    }

    [Fact]
    public async Task JoinHighVolumeWaitModeNoHang()
    {
        var e = T.New("join_wait_high_volume_test", FourWay("join_wait_high_volume_test"), T.Pooled());
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 500; i++) await e.OnMsgAndWaitAsync(T.Msg("T", "{}")).WaitAsync(TimeSpan.FromSeconds(10));
        })));
        T.Del("join_wait_high_volume_test");
    }

    [Fact]
    public async Task JoinTimeoutDoesNotBlockDownstreamFallback()
    {
        var rec = await Run("join_timeout_fallback_test", T.Chain("join_timeout_fallback_test",
            [Fork, T.Js("A1"), Delay("DLY", 2000), T.Js("A2"), T.Js("B2"), Join("J1", 1), T.Js("F1"), T.Js("outF"), T.Js("X"), T.Js("Y"), Join("J2", 6), T.Js("outJ")],
            [("fork", "A1", "Success"), ("fork", "DLY", "Success"), ("fork", "B2", "Success"), ("A1", "J1", "Success"), ("A2", "J1", "Success"), ("J1", "F1", "Failure"), ("F1", "outF", "Success"),
             ("J1", "X", "Success"), ("J1", "Y", "Success"), ("X", "J2", "Success"), ("Y", "J2", "Success"), ("B2", "J2", "Success"), ("J2", "outJ", "Success")]), 5000);
        Assert.InRange(rec.Elapsed("outF")!.Value, 800, 1800);
        Assert.InRange(rec.Elapsed("outJ")!.Value, 1800, 4500);
        Assert.Contains("B2", rec.Merged("J2"));
        Assert.DoesNotContain("X", rec.Merged("J2"));
        Assert.DoesNotContain("Y", rec.Merged("J2"));
    }

    [Fact]
    public async Task InclusiveMultiRelationNoEarlyCompletion()
    {
        const string slow = "var s=Date.now(); while(Date.now()-s<100){}; msg='slow'; " + Identity;
        var config = T.Config(c => c.Pool = new WorkerPool(1));
        var e = T.New("inclusive_multi_relation_test", T.Chain("inclusive_multi_relation_test",
            [T.Js("s"), """{"id":"inc","type":"inclusive","name":"inc","configuration":{"cases":[{"case":"metadata.route == 'all'","then":"Case1"},{"case":"metadata.route == 'all'","then":"Case2"}]}}""", T.Js("fastB"), T.Js("slowB", slow)],
            [("s", "inc", "Success"), ("inc", "fastB", "Case1"), ("inc", "slowB", "Case2")]), config);
        var rec = new Recorder();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(T.Msg("TEST_MSG_TYPE", """{"temperature":60}""", T.Md(("route", "all"))), Options.OnNodeCompleted(rec.OnComplete), Options.OnAllNodeCompleted(() => completed.TrySetResult()));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(rec.Elapsed("fastB"));
        Assert.NotNull(rec.Elapsed("slowB"));
        T.Del("inclusive_multi_relation_test");
    }
}
