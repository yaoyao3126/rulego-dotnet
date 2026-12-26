namespace RuleGo.Tests.Engine;

using Recorder = JoinBranchSemanticsTests.Recorder;

/// <summary>
/// Port of the nested-join and collect-node tests of engine/join_branch_semantics_test.go: a chain completes only after the
/// continuation of every join, and a join waits for a predecessor that is itself still collecting.
/// </summary>
public class JoinCompletionTests
{
    /// <summary>Whether the tail nodes had run when the chain reported completion.</summary>
    private sealed class Tails(params string[] ids)
    {
        private readonly ConcurrentDictionary<string, bool> _done = new();
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _doneAtCompletion = -1, _inSnapshot = -1;

        public Task Completed => _completed.Task;
        public int Done => _done.Count;
        public void OnEnd(IRuleContext? ctx, RuleMsg msg, Exception? err, string relation) { if (ids.Contains(ctx!.GetSelfId())) _done[ctx.GetSelfId()] = true; }
        public void OnAllCompleted() => _doneAtCompletion = _done.Count;
        public void OnChainCompleted(IRuleContext ctx, RuleChainRunSnapshot snapshot)
        {
            _inSnapshot = snapshot.Logs.Count(l => ids.Contains(l.Id));
            _completed.TrySetResult();
        }

        public void AssertRanBeforeCompletion()
        {
            Assert.Equal(ids.Order(), _done.Keys.Order());
            Assert.Equal(ids.Length, _doneAtCompletion);
            Assert.Equal(ids.Length, _inSnapshot);
        }
    }

    /// <summary>Collects like a join, then works, fails or throws as configured; later arrivals return at once.</summary>
    internal sealed class CollectNode : NodeBase
    {
        internal sealed class Settings
        {
            public int WorkMs { get; set; }
            public bool Fail { get; set; }
            public bool Throw { get; set; }
            public bool TellInCallback { get; set; }
            public bool ThrowInCallback { get; set; }
            public bool SilentOnCancel { get; set; }
        }

        private readonly Settings _config = new();
        public override string Type => "test/collect";
        public override INode New() => new CollectNode();
        public override void Init(Config ruleConfig, Configuration configuration) => Maps.Decode(configuration, _config);

        public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
        {
            var result = RuleMsg.New(0, "COLLECT_RESULT", DataTypes.Text, msg.Metadata, ctx.GetSelfId());
            if (_config.ThrowInCallback) { ctx.TellCollect(msg, _ => throw new InvalidOperationException("collect callback failed")); return; }
            if (_config.TellInCallback) { ctx.TellCollect(msg, _ => ctx.TellSuccess(result)); return; }
            var collected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!ctx.TellCollect(msg, _ => collected.TrySetResult())) return;
            using var timeout = ctx.Context.WithTimeout(TimeSpan.FromSeconds(1));
            try { await collected.Task.WaitAsync(timeout.Context.Token); }
            catch (OperationCanceledException)
            {
                if (_config.SilentOnCancel && ctx.Context.Err is not null) return;
                await ctx.TellFailure(msg, timeout.Context.Err);
                return;
            }
            if (_config.Throw) throw new InvalidOperationException("business failed");
            await Task.Delay(_config.WorkMs);
            if (_config.Fail) await ctx.TellFailure(msg, new RuleGoException("business failed")); else await ctx.TellSuccess(result);
        }
    }

    private sealed class TellThenThrowNode : NodeBase
    {
        public override string Type => "test/tell-then-throw";
        public override INode New() => new TellThenThrowNode();
        protected override void OnMsg(IRuleContext ctx, RuleMsg msg) { ctx.TellSuccess(msg); throw new InvalidOperationException("failed after tell"); }
    }

    static JoinCompletionTests()
    {
        RuleComponentRegistry.Default.Register(new CollectNode());
        RuleComponentRegistry.Default.Register(new TellThenThrowNode());
    }

    private const string Fork = """{"id":"fork","type":"fork"}""";
    private const string Identity = "return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':dataType};";
    private static string End(string id) => $$"""{"id":"{{id}}","type":"end"}""";
    private static string Delay(string id, int ms) => $$$"""{"id":"{{{id}}}","type":"delay","configuration":{"delayMs":"{{{ms}}}"}}""";
    private static string Join(string id, int timeout = 5) => $$$"""{"id":"{{{id}}}","type":"join","configuration":{"mergeToMap":true,"timeout":{{{timeout}}}}}""";
    /// <summary>A join that emits its branches as a list, which an outer join keeps under this join's id instead of spreading it.</summary>
    private static string ListJoin(string id) => $$"""{"id":"{{id}}","type":"join"}""";
    private static string Collect(string id, string settings) => $$$"""{"id":"{{{id}}}","type":"test/collect","configuration":{{{{settings}}}}}""";
    private static string Unique(string name) => $"{name}_{T.Id()}";

    private static async Task RunAsync(IRuleEngine e, Tails tails, string data = "{}")
    {
        // With a context of its own, the engine cancels the run on completion: a completion that comes early also stops the tail.
        using var own = Context.Background.WithCancel();
        e.OnMsg(T.Msg("T", data), Options.OnEnd(tails.OnEnd), Options.OnRuleChainCompleted(tails.OnChainCompleted), Options.WithContext(own.Context),
            Options.OnAllNodeCompleted(tails.OnAllCompleted));
        await tails.Completed.WaitAsync(TimeSpan.FromSeconds(5));
        tails.AssertRanBeforeCompletion();
    }

    private static async Task AssertCompletesAfterTails(string name, string[] nodes, IEnumerable<(string, string, string)> conns, string[] tails, string data = "{}")
    {
        var id = Unique(name);
        var e = T.New(id, T.Chain(id, nodes, conns), T.Pooled());
        try { await RunAsync(e, new(tails), data); }
        finally { T.Del(id); }
    }

    private static async Task<Recorder> Record(string name, string[] nodes, IEnumerable<(string, string, string)> conns, string until)
    {
        var id = Unique(name);
        var e = T.New(id, T.Chain(id, nodes, conns), T.Pooled());
        var rec = new Recorder();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(T.Msg("T", "{}"), Options.OnNodeCompleted(rec.OnComplete), Options.OnRuleChainCompleted((_, _) => completed.TrySetResult()));
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        T.Del(id);
        Assert.True(rec.Elapsed(until) is not null, $"{until} should run before the chain completes");
        return rec;
    }

    // fork → fast(150) → J1 → J2 → end;  fork → J1;  fork → slow(700) → J2
    private static string TwoLevels(string id) => T.Chain(id, [Fork, Delay("fast", 150), Delay("slow", 700), Join("J1"), Join("J2"), End("end")],
        T.Success(("fork", "fast"), ("fork", "J1"), ("fork", "slow"), ("fast", "J1"), ("J1", "J2"), ("slow", "J2"), ("J2", "end")));

    [Fact]
    public async Task NestedJoins_CompleteAfterContinuation()
    {
        var id = Unique("join_nested_completion");
        var e = T.New(id, TwoLevels(id), T.Pooled());
        await RunAsync(e, new("end"));
        var tails = new Tails("end");
        await e.OnMsgAndWaitAsync(T.Msg("T", "{}"), Options.OnEnd(tails.OnEnd)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, tails.Done);
        T.Del(id);
    }

    [Fact]
    public Task NestedJoins_FannedOutContinuation() => AssertCompletesAfterTails("join_nested_fanout",
        [Fork, T.Js("A"), Join("J1"), T.Js("M"), Delay("L", 300), Delay("B", 700), Join("J2"), End("end")],
        T.Success(("fork", "A"), ("fork", "B"), ("A", "J1"), ("J1", "M"), ("M", "J2"), ("M", "L"), ("B", "J2"), ("J2", "end")), ["end"]);

    [Fact]
    public Task NestedJoins_ThreeLevels() => AssertCompletesAfterTails("join_three_levels",
        [Fork, T.Js("A"), Delay("B", 200), Delay("C", 400), Join("J1"), Join("J2"), Join("J3"), End("end")],
        T.Success(("fork", "A"), ("fork", "B"), ("fork", "C"), ("A", "J1"), ("B", "J2"), ("C", "J3"), ("J1", "J2"), ("J2", "J3"), ("J3", "end")), ["end"]);

    [Fact]
    public Task NestedJoins_OuterPredecessorSkippedByCondition() => AssertCompletesAfterTails("join_skipped_predecessor",
        [Fork, T.Js("A"), Join("J1"), """{"id":"switch","type":"jsFilter","configuration":{"jsScript":"return msg.temperature > 50;"}}""", T.Js("tA"), T.Js("tB"), Join("J2"), End("end")],
        [("fork", "A", "Success"), ("fork", "switch", "Success"), ("A", "J1", "Success"), ("switch", "tA", "True"), ("switch", "tB", "False"),
         ("tB", "J2", "Success"), ("J1", "J2", "Success"), ("J2", "end", "Success")], ["end"], """{"temperature":60}""");

    [Fact]
    public Task NestedJoins_OuterTimesOut() => AssertCompletesAfterTails("join_outer_timeout",
        [Fork, T.Js("A"), Join("J1"), Delay("B", 2000), Join("J2", 1), End("end")],
        [("fork", "A", "Success"), ("fork", "B", "Success"), ("A", "J1", "Success"), ("J1", "J2", "Success"), ("B", "J2", "Success"), ("J2", "end", "Failure")], ["end"]);

    [Fact]
    public Task NestedJoins_ContinuationFeedsTwoOuterJoins() => AssertCompletesAfterTails("join_two_outer",
        [Fork, T.Js("A"), Join("J1"), T.Js("M"), Delay("B", 300), Join("J2"), End("end1"), Delay("C", 500), Join("J3"), End("end2")],
        T.Success(("fork", "A"), ("fork", "B"), ("fork", "C"), ("A", "J1"), ("J1", "M"), ("M", "J2"), ("B", "J2"), ("J2", "end1"), ("M", "J3"), ("C", "J3"), ("J3", "end2")), ["end1", "end2"]);

    [Fact]
    public Task SingleJoin_CompletesAfterTail() => AssertCompletesAfterTails("join_single",
        [Fork, Delay("A", 100), Delay("B", 200), Join("J"), End("end")], T.Success(("fork", "A"), ("fork", "B"), ("A", "J"), ("B", "J"), ("J", "end")), ["end"]);

    [Fact]
    public Task NestedJoins_LeafWithoutEndNode() => AssertCompletesAfterTails("join_leaf",
        [Fork, Delay("fast", 150), Delay("slow", 700), Join("J1"), Join("J2"), T.Js("leaf")],
        T.Success(("fork", "fast"), ("fork", "J1"), ("fork", "slow"), ("fast", "J1"), ("J1", "J2"), ("slow", "J2"), ("J2", "leaf")), ["leaf"]);

    [Fact]
    public async Task NestedJoins_InSubChain_TailIsInFlowOutput()
    {
        var sub = Unique("join_nested_flow_sub");
        T.New(sub, T.Chain(sub, [Fork, Delay("fast", 150), Delay("slow", 700), Join("J1"), Join("J2"), T.Js("tailSub")],
            T.Success(("fork", "fast"), ("fork", "J1"), ("fork", "slow"), ("fast", "J1"), ("J1", "J2"), ("slow", "J2"), ("J2", "tailSub"))), T.Pooled());
        var rec = await Record("join_nested_flow", [$$$"""{"id":"f","type":"flow","configuration":{"extend":false,"targetId":"{{{sub}}}"}}""", T.Js("out", Identity)], T.Success(("f", "out")), "out");
        var branch = Assert.IsType<Dict>(Assert.Single(Assert.IsType<List<object?>>(GoJson.Parse(rec.Output("f")))));
        Assert.Equal("tailSub", branch["nodeId"]);
        T.Del(sub);
    }

    private static async Task<List<Dict>> RunLoop(string name, string[] nodes, IEnumerable<(string, string, string)> conns)
    {
        var rec = await Record(name, nodes, conns, "out");
        return [.. Assert.IsType<List<object?>>(GoJson.Parse(rec.Output("out"))).Select(x => Assert.IsType<Dict>(x))];
    }

    private static string LoopJs(string id) => T.Js(id, $"msg='{id}'+metadata._loopItem; {Identity}");

    [Fact]
    public async Task NestedJoins_InLoopBody_EachRoundIsWhole()
    {
        var merged = await RunLoop("join_loop_nested",
            ["""{"id":"forNode","type":"for","configuration":{"range":"1..2","do":"bodyFork","mode":1}}""", """{"id":"bodyFork","type":"fork"}""", Delay("bFastD", 50), Delay("bSlowD", 200),
             Join("J1"), Join("J2"), LoopJs("bFast"), LoopJs("bSlow"), T.Js("tail", Identity), T.Js("out", Identity)],
            T.Success(("bodyFork", "bFastD"), ("bodyFork", "bSlowD"), ("bodyFork", "J1"), ("bFastD", "bFast"), ("bSlowD", "bSlow"), ("bFast", "J1"), ("J1", "J2"), ("bSlow", "J2"), ("J2", "tail"), ("forNode", "out")));
        Assert.Equal(["bFast1|bSlow1", "bFast2|bSlow2"], merged.Select(m => $"{m["bFast"]}|{m["bSlow"]}").Order());
    }

    [Fact]
    public async Task NestedJoins_ContextCancelledWhileWaiting_Completes()
    {
        var id = Unique("join_nested_cancel");
        var e = T.New(id, TwoLevels(id), T.Pooled());
        using var cancel = Context.Background.WithCancel();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(T.Msg("T", "{}"), Options.WithContext(cancel.Context), Options.OnAllNodeCompleted(() => completed.TrySetResult()));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        cancel.Cancel();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        T.Del(id);
    }

    [Fact]
    public async Task NestedJoins_HighVolume_NeitherHangNorReturnEarly()
    {
        var id = Unique("join_nested_volume");
        var e = T.New(id, T.Chain(id, [Fork, Delay("A", 30), Delay("B", 60), Join("J1"), Join("J2"), T.Js("end")],
            T.Success(("fork", "A"), ("fork", "B"), ("fork", "J1"), ("A", "J1"), ("J1", "J2"), ("B", "J2"), ("J2", "end"))), T.Pooled());
        var early = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 30; i++)
            {
                var tails = new Tails("end");
                await e.OnMsgAndWaitAsync(T.Msg("T", "{}"), Options.OnEnd(tails.OnEnd)).WaitAsync(TimeSpan.FromSeconds(5));
                if (tails.Done == 0) Interlocked.Increment(ref early);
            }
        })));
        Assert.Equal(0, early);
        T.Del(id);
    }

    // fork → fast(100) → C(work 200) → J2 → end;  fork → C;  fork → other(150) → otherOut → J2
    [Fact]
    public async Task Join_WaitsForCollectingPredecessor()
    {
        var rec = await Record("join_collect_pred", [Fork, Delay("fast", 100), Delay("other", 150), T.Js("otherOut"), Collect("C", "\"workMs\":200"), Join("J2"), T.Js("end")],
            T.Success(("fork", "fast"), ("fork", "C"), ("fork", "other"), ("fast", "C"), ("other", "otherOut"), ("otherOut", "J2"), ("C", "J2"), ("J2", "end")), "end");
        Assert.Equal(["C", "otherOut"], rec.Merged("J2").Keys.Order());
        Assert.True(rec.Elapsed("end") >= 290);
    }

    // fork → A → C(work 200) → M → J2 → end;  fork → C;  fork → B → J2
    [Fact]
    public async Task Join_WaitsForCollectingAncestor()
    {
        var rec = await Record("join_collect_ancestor", [Fork, T.Js("A"), Collect("C", "\"workMs\":200"), T.Js("M"), T.Js("B"), Join("J2"), T.Js("end")],
            T.Success(("fork", "A"), ("fork", "C"), ("fork", "B"), ("A", "C"), ("C", "M"), ("M", "J2"), ("B", "J2"), ("J2", "end")), "end");
        Assert.Equal(["B", "M"], rec.Merged("J2").Keys.Order());
    }

    // A collecting predecessor that fails sends nothing on; the join is released when its subtree drains, not by its own timeout.
    [Fact]
    public async Task Join_ReleasedWhenCollectingPredecessorFails()
    {
        var rec = await Record("join_collect_failure", [Fork, Collect("C", "\"workMs\":200,\"fail\":true"), Delay("other", 100), T.Js("otherOut"), Join("J2", 1), T.Js("end")],
            T.Success(("fork", "C"), ("fork", "other"), ("other", "otherOut"), ("otherOut", "J2"), ("C", "J2"), ("J2", "end")), "end");
        Assert.True(rec.Elapsed("end") < 900);
        Assert.Equal(["otherOut"], rec.Merged("J2").Keys);
    }

    [Fact]
    public async Task NestedJoins_FastBranches_NothingLost()
    {
        var id = Unique("join_nested_fast");
        var e = T.New(id, T.Chain(id, [Fork, T.Js("A"), ListJoin("J1"), T.Js("B"), Join("J2"), T.Js("end")],
            T.Success(("fork", "A"), ("fork", "J1"), ("fork", "B"), ("A", "J1"), ("J1", "J2"), ("B", "J2"), ("J2", "end"))), T.Pooled());
        for (var i = 0; i < 100; i++)
        {
            var rec = new Recorder();
            if (i % 2 == 0)
            {
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                e.OnMsg(T.Msg("T", "{}"), Options.OnNodeCompleted(rec.OnComplete), Options.OnRuleChainCompleted((_, _) => completed.TrySetResult()));
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            else
            {
                var tails = new Tails("end");
                await e.OnMsgAndWaitAsync(T.Msg("T", "{}"), Options.OnNodeCompleted(rec.OnComplete), Options.OnEnd(tails.OnEnd)).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                Assert.Equal(1, tails.Done);
            }
            Assert.Equal(["B", "J1"], rec.Merged("J2").Keys.Order());
        }
        T.Del(id);
    }

    [Fact]
    public async Task CollectNode_InSubChain()
    {
        var sub = Unique("join_collect_sub");
        T.New(sub, T.Chain(sub, [Fork, T.Js("A"), Collect("C", "\"workMs\":50"), T.Js("M"), T.Js("B"), Join("J2"), T.Js("tailSub", "msg=JSON.stringify(msg); " + Identity)],
            T.Success(("fork", "A"), ("fork", "C"), ("fork", "B"), ("A", "C"), ("C", "M"), ("M", "J2"), ("B", "J2"), ("J2", "tailSub"))), T.Pooled());
        var rec = await Record("join_collect_flow", [$$$"""{"id":"f","type":"flow","configuration":{"extend":false,"targetId":"{{{sub}}}"}}""", T.Js("out", Identity)], T.Success(("f", "out")), "out");
        var branch = Assert.IsType<Dict>(Assert.Single(Assert.IsType<List<object?>>(GoJson.Parse(rec.Output("out")))));
        var data = Assert.IsType<Dict>(branch["msg"])["data"]!.ToString();
        Assert.Contains("\"M\":\"M\"", data);
        Assert.Contains("\"B\":\"B\"", data);
        T.Del(sub);
    }

    [Fact]
    public async Task CollectNode_InLoopBody()
    {
        var merged = await RunLoop("join_loop_collect",
            ["""{"id":"forNode","type":"for","configuration":{"range":"1..3","do":"bodyFork","mode":1}}""", """{"id":"bodyFork","type":"fork"}""", T.Js("A"), Collect("C", "\"workMs\":20"), T.Js("B"),
             Join("J2"), T.Js("tail", Identity), T.Js("out", Identity)],
            T.Success(("bodyFork", "A"), ("bodyFork", "C"), ("bodyFork", "B"), ("A", "C"), ("C", "J2"), ("B", "J2"), ("J2", "tail"), ("forNode", "out")));
        Assert.Equal(3, merged.Count);
        Assert.All(merged, m => Assert.Equal(["B", "C"], m.Keys.Order()));
    }

    [Fact]
    public Task CollectNode_ThrowsAfterCollecting_ChainCompletes() => AssertCompletesAfterTails("join_collect_throws",
        [Fork, T.Js("A"), Collect("C", "\"throw\":true"), Delay("B", 100), End("end")], T.Success(("fork", "A"), ("fork", "B"), ("A", "C"), ("B", "end")), ["end"]);

    [Fact]
    public Task CollectNode_CallbackThrows_ChainCompletes() => AssertCompletesAfterTails("join_callback_throws",
        [Fork, T.Js("A"), Collect("C", "\"throwInCallback\":true"), Delay("B", 50), End("end")], T.Success(("fork", "A"), ("fork", "C"), ("fork", "B"), ("A", "C"), ("B", "end")), ["end"]);

    [Fact]
    public async Task CollectNode_TellsInsideCallback()
    {
        var id = Unique("join_collect_callback");
        var e = T.New(id, T.Chain(id, [Fork, T.Js("A"), Collect("C", "\"tellInCallback\":true"), End("endC"), Delay("B", 100), End("endB")],
            T.Success(("fork", "A"), ("fork", "B"), ("A", "C"), ("C", "endC"), ("B", "endB"))), T.Pooled());
        for (var i = 0; i < 20; i++)
        {
            var rec = new Recorder();
            await e.OnMsgAndWaitAsync(T.Msg("T", "{}"), Options.OnNodeCompleted(rec.OnComplete)).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.NotNull(rec.Elapsed("endC"));
            Assert.NotNull(rec.Elapsed("endB"));
        }
        T.Del(id);
    }

    // The engine stops while C waits for A, and C returns without telling anything.
    [Fact]
    public async Task CollectNode_ReturnsSilentlyOnCancel_ChainCompletes()
    {
        var id = Unique("join_collect_cancel");
        var e = T.New(id, T.Chain(id, [Fork, Delay("A", 150), Collect("C", "\"silentOnCancel\":true"), Delay("B", 50), End("end")],
            T.Success(("fork", "A"), ("fork", "C"), ("fork", "B"), ("A", "C"), ("B", "end"))), T.Pooled());
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(T.Msg("T", "{}"), Options.OnRuleChainCompleted((_, _) => completed.TrySetResult()));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        using var stop = Context.Background.WithTimeout(TimeSpan.FromMilliseconds(50));
        await e.StopAsync(stop.Context);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        T.Del(id);
    }

    [Fact]
    public async Task FastBranches_HighVolume_NeitherHangNorLoseABranch()
    {
        var id = Unique("join_fast_volume");
        var e = T.New(id, T.Chain(id, [Fork, T.Js("A"), ListJoin("J1"), T.Js("B"), ListJoin("J2"), T.Js("C"), Join("J3"), T.Js("end")],
            T.Success(("fork", "A"), ("fork", "J1"), ("fork", "B"), ("fork", "J2"), ("fork", "C"), ("A", "J1"), ("B", "J2"), ("J1", "J3"), ("J2", "J3"), ("C", "J3"), ("J3", "end"))), T.Pooled());
        int early = 0, lost = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                var (tails, rec) = (new Tails("end"), new Recorder());
                await e.OnMsgAndWaitAsync(T.Msg("T", "{}"), Options.OnEnd(tails.OnEnd), Options.OnNodeCompleted(rec.OnComplete)).WaitAsync(TimeSpan.FromSeconds(5));
                if (tails.Done == 0) Interlocked.Increment(ref early);
                if (rec.Output("J3").Length == 0 || !rec.Merged("J3").Keys.Order().SequenceEqual(["C", "J1", "J2"])) Interlocked.Increment(ref lost);
            }
        })));
        Assert.Equal((0, 0), (early, lost));
        T.Del(id);
    }

    [Fact]
    public Task NodeThrowsAfterTell_CompletionWaitsForWhatItSent() => AssertCompletesAfterTails("throw_after_tell",
        [Fork, """{"id":"P","type":"test/tell-then-throw"}""", Delay("wait", 300), T.Js("slow"), Delay("B", 50), T.Js("bTail")],
        T.Success(("fork", "P"), ("fork", "B"), ("P", "wait"), ("wait", "slow"), ("B", "bTail")), ["slow", "bTail"]);
}
