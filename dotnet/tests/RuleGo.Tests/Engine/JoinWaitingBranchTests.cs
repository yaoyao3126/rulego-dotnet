namespace RuleGo.Tests.Engine;

using Recorder = JoinBranchSemanticsTests.Recorder;

/// <summary>Port of engine/join_waiting_branch_test.go: a branch that suspended has not finished, so a join does not count it as skipped.</summary>
public class JoinWaitingBranchTests
{
    /// <summary>Stops at itself; with resumeMs it goes on in the same run after that time.</summary>
    private sealed class SuspendNode : NodeBase
    {
        internal sealed class Settings { public int ResumeMs { get; set; } public string Relation { get; set; } = RelationTypes.Suspend; }
        private readonly Settings _config = new();
        private bool _resumed;
        public override string Type => "test/suspend";
        public override INode New() => new SuspendNode();
        public override void Init(Config ruleConfig, Configuration configuration) => Maps.Decode(configuration, _config);
        protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
        {
            if (_resumed) { ctx.TellSuccess(msg); return; }
            ctx.DoOnEnd(msg, null, _config.Relation);
            if (_config.ResumeMs == 0) return;
            _resumed = true;
            ctx.TellSelf(msg, _config.ResumeMs);
        }
    }

    static JoinWaitingBranchTests() => RuleComponentRegistry.Default.Register(new SuspendNode());

    private const string Fork = """{"id":"fork","type":"fork"}""";
    private static string Suspend(string settings = "") => $$$"""{"id":"S","type":"test/suspend","configuration":{{{{settings}}}}}""";
    private static string Join(int timeout) => $$$"""{"id":"J","type":"join","configuration":{"mergeToMap":true,"timeout":{{{timeout}}}}}""";

    private static async Task<Recorder> Run(string name, int waitMs, string[] nodes, (string, string)[] conns, params RuleContextOption[] opts)
    {
        var id = $"{name}_{T.Id()}";
        var e = (RuleEngine)T.New(id, T.Chain(id, nodes, T.Success(conns)), T.Pooled());
        var rec = new Recorder();
        e.OnMsg(T.Msg("TEST_MSG_TYPE", """{"temperature":60}"""), [.. opts, Options.OnNodeCompleted(rec.OnComplete)]);
        await Task.Delay(waitMs);
        Assert.Equal(0, e.Shutdown.ActiveOperations);
        T.Del(id);
        return rec;
    }

    [Theory, InlineData(""), InlineData("Suspend")]
    public async Task Join_WaitsForSuspendedPredecessor(string relation)
    {
        var rec = await Run("join_suspended_pred", 2000, [Fork, Suspend($"\"relation\":\"{relation}\""), T.Js("B"), Join(1), T.Js("end")],
            [("fork", "S"), ("fork", "B"), ("S", "J"), ("B", "J"), ("J", "end")]);
        Assert.NotNull(rec.Elapsed("B"));
        Assert.Null(rec.Elapsed("end"));
    }

    // A was never dispatched; judged on its own it looks like a branch a condition skipped.
    [Fact]
    public async Task Join_WaitsForPredecessorBehindSuspendedNode()
    {
        var rec = await Run("join_suspended_ancestor", 2000, [Fork, Suspend(), T.Js("A"), T.Js("B"), Join(1), T.Js("end")],
            [("fork", "S"), ("fork", "B"), ("S", "A"), ("A", "J"), ("B", "J"), ("J", "end")]);
        Assert.NotNull(rec.Elapsed("B"));
        Assert.Null(rec.Elapsed("end"));
    }

    [Fact]
    public async Task Join_InRestoredRun_WaitsForSuspendedNode()
    {
        var rec = await Run("join_restore_suspended", 2000, [Fork, T.Js("A"), Suspend(), Join(1), T.Js("end")],
            [("fork", "A"), ("fork", "S"), ("A", "J"), ("S", "J"), ("J", "end")], Options.RestoreNodes(NodeRequest.Execute("A"), NodeRequest.Execute("S")));
        Assert.NotNull(rec.Elapsed("A"));
        Assert.Null(rec.Elapsed("end"));
    }

    [Fact]
    public async Task Join_IgnoresSuspendedBranchThatDoesNotFeedIt()
    {
        var rec = await Run("join_suspended_bypass", 1000, [Fork, Suspend(), T.Js("X"), T.Js("B"), Join(3), T.Js("end")],
            [("fork", "S"), ("fork", "B"), ("S", "X"), ("B", "J"), ("J", "end")]);
        Assert.Equal(["B"], rec.Merged("J").Keys);
        Assert.NotNull(rec.Elapsed("end"));
    }

    [Fact]
    public async Task Join_FiresOnceSuspendedPredecessorDelivers()
    {
        var rec = await Run("join_suspended_resume", 2000, [Fork, Suspend("\"resumeMs\":300"), T.Js("SOut"), T.Js("B"), Join(3), T.Js("end")],
            [("fork", "S"), ("fork", "B"), ("S", "SOut"), ("SOut", "J"), ("B", "J"), ("J", "end")]);
        Assert.Equal(["B", "SOut"], rec.Merged("J").Keys.Order());
        Assert.NotNull(rec.Elapsed("end"));
    }

    // S goes on after 300 ms and its continuation takes 400 more: the join must not be released in between.
    [Fact]
    public async Task Join_WaitsWhileResumedBranchIsUnderWay()
    {
        var rec = await Run("join_suspended_continuation", 2000,
            [Fork, Suspend("\"resumeMs\":300"), """{"id":"D","type":"delay","configuration":{"delayMs":"400"}}""", T.Js("Slow"), T.Js("B"), Join(3), T.Js("end")],
            [("fork", "S"), ("fork", "B"), ("S", "D"), ("D", "Slow"), ("Slow", "J"), ("B", "J"), ("J", "end")]);
        Assert.Equal(["B", "Slow"], rec.Merged("J").Keys.Order());
        Assert.True(rec.Elapsed("end") >= rec.Elapsed("Slow"));
    }
}
