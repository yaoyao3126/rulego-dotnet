namespace RuleGo.Tests.Engine;

/// <summary>
/// Port of the switch/inclusive + join scenarios in test/test_rule_context_test.go
/// (TestInclusiveBranchWithJoin … TestDoubleNestedJoin). The join must wait only for
/// the branches that were actually taken and emit exactly once.
/// </summary>
public class BranchJoinScenarioTests
{
    private const string C1 = "msg.temperature>=20 && msg.temperature<=50=>Case1";

    /// <summary>Nodes are "id:type[case=>rel;…]"; edges are "from-Rel->to".</summary>
    private static string Build(string id, string nodes, string edges)
    {
        var list = nodes.Split(", ").Select(n =>
        {
            var (nid, type) = (n[..n.IndexOf(':')], n[(n.IndexOf(':') + 1)..]);
            if (type == "js") return T.Js(nid);
            if (type == "join") return GoJson.Serialize(new Dict { ["id"] = nid, ["type"] = "join", ["configuration"] = new Dict { ["timeout"] = 5 } });
            if (type == "fork") return GoJson.Serialize(new Dict { ["id"] = nid, ["type"] = "fork" });
            var b = type.IndexOf('[');
            var cases = type[(b + 1)..^1].Split("; ").Select(c => (object?)new Dict { ["case"] = c[..c.IndexOf("=>")], ["then"] = c[(c.IndexOf("=>") + 2)..] }).ToList();
            return GoJson.Serialize(new Dict { ["id"] = nid, ["type"] = type[..b], ["configuration"] = new Dict { ["cases"] = cases } });
        });
        var conns = edges.Split(", ").Select(e =>
        {
            var arrow = e.IndexOf("->");
            var left = e[..arrow];
            var dash = left.LastIndexOf('-');
            return (left[..dash], e[(arrow + 2)..], left[(dash + 1)..]);
        });
        return T.Chain(id, list, conns);
    }

    private const string SwInc = "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], inclusive_node:inclusive[msg.temperature>=30=>Inner1; msg.temperature<=40=>Inner2], branch_high:js, branch_low:js, branch_cold:js, join_node:join";
    private const string SwIncE = "switch_node-Case1->inclusive_node, switch_node-Case2->branch_cold, inclusive_node-Inner1->branch_high, inclusive_node-Inner2->branch_low, branch_high-Success->join_node, branch_low-Success->join_node, branch_cold-Success->join_node";
    private const string IncSw = "inclusive_node:inclusive[" + C1 + "; msg.temperature>30=>Case2], switch1:switch[msg.temperature<=35=>Warm; msg.temperature>35=>Hot], switch2:switch[msg.temperature<=40=>Medium; msg.temperature>40=>VeryHot], warm_node:js, hot_node:js, medium_node:js, veryhot_node:js, join_node:join";
    private const string IncSwE = "inclusive_node-Case1->switch1, inclusive_node-Case2->switch2, switch1-Warm->warm_node, switch1-Hot->hot_node, switch2-Medium->medium_node, switch2-VeryHot->veryhot_node, warm_node-Success->join_node, hot_node-Success->join_node, medium_node-Success->join_node, veryhot_node-Success->join_node";
    private const string SwJoin = "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], fork_node:fork, inner_branch_a:js, inner_branch_b:js, inner_join:join, inner_process:js, case2_node:js, outer_join:join";
    private const string SwJoinE = "switch_node-Case1->fork_node, switch_node-Case2->case2_node, fork_node-default->inner_branch_a, fork_node-default->inner_branch_b, inner_branch_a-Success->inner_join, inner_branch_b-Success->inner_join, inner_join-Success->inner_process, inner_process-Success->outer_join, case2_node-Success->outer_join";

    public static TheoryData<string, string, string, int, string> Scenarios => new()
    {
        { "InclusiveBranch_SingleNodePerBranch", "inclusive_node:inclusive[" + C1 + "; msg.temperature>50=>Case2], branch1_node:js, branch2_node:js, join_node:join",
          "inclusive_node-Case1->branch1_node, inclusive_node-Case2->branch2_node, branch1_node-Success->join_node, branch2_node-Success->join_node", 35, "branch1_node" },
        { "InclusiveBranch_MultipleNodesInBranch", "inclusive_node:inclusive[" + C1 + "; msg.temperature>50=>Case2], branch1_node:js, branch2_node1:js, branch2_node2:js, join_node:join",
          "inclusive_node-Case1->branch1_node, inclusive_node-Case2->branch2_node1, branch1_node-Success->join_node, branch2_node1-Success->branch2_node2, branch2_node2-Success->join_node", 35, "branch1_node" },
        { "InclusiveBranch_BothBranchesMatch", "inclusive_node:inclusive[" + C1 + "; msg.temperature>30=>Case2], branch1_node:js, branch2_node:js, join_node:join",
          "inclusive_node-Case1->branch1_node, inclusive_node-Case2->branch2_node, branch1_node-Success->join_node, branch2_node-Success->join_node", 35, "branch1_node,branch2_node" },
        { "SwitchBranch_SingleNodePerBranch", "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], branch1_node:js, branch2_node:js, join_node:join",
          "switch_node-Case1->branch1_node, switch_node-Case2->branch2_node, branch1_node-Success->join_node, branch2_node-Success->join_node", 35, "branch1_node" },
        { "SwitchBranch_MultipleNodesInBranch", "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], branch1_node:js, branch2_node1:js, branch2_node2:js, join_node:join",
          "switch_node-Case1->branch1_node, switch_node-Case2->branch2_node1, branch1_node-Success->join_node, branch2_node1-Success->branch2_node2, branch2_node2-Success->join_node", 35, "branch1_node" },
        { "SwitchBranch_Case2Match", "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], branch1_node:js, branch2_node1:js, branch2_node2:js, join_node:join",
          "switch_node-Case1->branch1_node, switch_node-Case2->branch2_node1, branch1_node-Success->join_node, branch2_node1-Success->branch2_node2, branch2_node2-Success->join_node", 60, "branch2_node2" },
        { "Switch_NestedInclusive_AllInnerMatch", SwInc, SwIncE, 35, "branch_high,branch_low" },
        { "Switch_NestedInclusive_PartialInnerMatch", SwInc, SwIncE, 25, "branch_low" },
        { "Switch_NestedInclusive_OuterCase2Match", SwInc, SwIncE, 60, "branch_cold" },
        { "Inclusive_NestedSwitch_AllOuterMatch", IncSw, IncSwE, 35, "medium_node,warm_node" },
        { "Inclusive_NestedSwitch_PartialOuterMatch", IncSw, IncSwE, 25, "warm_node" },
        { "Inclusive_NestedSwitch_InnerSwitchMatch", IncSw, IncSwE, 55, "veryhot_node" },
        { "Switch_BranchInternalJoin_SingleBranch", SwJoin, SwJoinE, 35, "@fork_node" },
        { "Switch_BranchInternalJoin_Case2Match", SwJoin, SwJoinE, 60, "case2_node" },
        { "Inclusive_BothBranchesInternalJoin",
          "inclusive_node:inclusive[" + C1 + "; msg.temperature>30=>Case2], fork1:fork, fork2:fork, branch1_a:js, branch1_b:js, branch2_a:js, branch2_b:js, inner_join1:join, inner_join2:join, process1:js, process2:js, outer_join:join",
          "inclusive_node-Case1->fork1, inclusive_node-Case2->fork2, fork1-default->branch1_a, fork1-default->branch1_b, fork2-default->branch2_a, fork2-default->branch2_b, branch1_a-Success->inner_join1, branch1_b-Success->inner_join1, branch2_a-Success->inner_join2, branch2_b-Success->inner_join2, inner_join1-Success->process1, inner_join2-Success->process2, process1-Success->outer_join, process2-Success->outer_join",
          35, "@fork1,fork2" },
        { "Inclusive_SingleBranchInternalJoin",
          "inclusive_node:inclusive[" + C1 + "; msg.temperature>30=>Case2], fork1:fork, branch1_a:js, branch1_b:js, inner_join1:join, process1:js, branch2_single:js, outer_join:join",
          "inclusive_node-Case1->fork1, inclusive_node-Case2->branch2_single, fork1-default->branch1_a, fork1-default->branch1_b, branch1_a-Success->inner_join1, branch1_b-Success->inner_join1, inner_join1-Success->process1, process1-Success->outer_join, branch2_single-Success->outer_join",
          25, "@fork1" },
        { "Switch_Inclusive_InternalForkJoin",
          "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], inclusive_node:inclusive[msg.temperature>=30=>High; msg.temperature<=40=>Low], fork_high:fork, fork_low:fork, high_a:js, high_b:js, low_a:js, low_b:js, inner_join_high:join, inner_join_low:join, process_high:js, process_low:js, case2_node:js, outer_join:join",
          "switch_node-Case1->inclusive_node, switch_node-Case2->case2_node, inclusive_node-High->fork_high, inclusive_node-Low->fork_low, fork_high-default->high_a, fork_high-default->high_b, fork_low-default->low_a, fork_low-default->low_b, high_a-Success->inner_join_high, high_b-Success->inner_join_high, low_a-Success->inner_join_low, low_b-Success->inner_join_low, inner_join_high-Success->process_high, inner_join_low-Success->process_low, process_high-Success->outer_join, process_low-Success->outer_join, case2_node-Success->outer_join",
          35, "@fork_high,fork_low" },
        // Same topology wired the way the fork node actually emits (Success), proving the nested joins work.
        { "Switch_Inclusive_InternalForkJoin_SuccessEdges",
          "switch_node:switch[" + C1 + "; msg.temperature>50=>Case2], inclusive_node:inclusive[msg.temperature>=30=>High; msg.temperature<=40=>Low], fork_high:fork, fork_low:fork, high_a:js, high_b:js, low_a:js, low_b:js, inner_join_high:join, inner_join_low:join, process_high:js, process_low:js, case2_node:js, outer_join:join",
          "switch_node-Case1->inclusive_node, switch_node-Case2->case2_node, inclusive_node-High->fork_high, inclusive_node-Low->fork_low, fork_high-Success->high_a, fork_high-Success->high_b, fork_low-Success->low_a, fork_low-Success->low_b, high_a-Success->inner_join_high, high_b-Success->inner_join_high, low_a-Success->inner_join_low, low_b-Success->inner_join_low, inner_join_high-Success->process_high, inner_join_low-Success->process_low, process_high-Success->outer_join, process_low-Success->outer_join, case2_node-Success->outer_join",
          35, "process_high,process_low" },
        { "Switch_BranchInternalJoin_SuccessEdges", SwJoin, SwJoinE.Replace("-default->", "-Success->"), 35, "inner_process" },
    };

    /// <summary>rule_context_test.go TestCreateRuleChainRunLog_LogsSortedByStartTs: snapshot logs are in start order.</summary>
    [Fact]
    public async Task RunSnapshot_LogsSortedByStartTs()
    {
        static string Delay(string id, int ms) => GoJson.Serialize(new Dict { ["id"] = id, ["type"] = "delay", ["configuration"] = new Dict { ["delayMs"] = ms.ToString(System.Globalization.CultureInfo.InvariantCulture) } });
        var id = T.Id();
        // Node ids sort opposite to execution order, so only start-time ordering passes; the delays keep start times
        // at least 20 ms apart so the millisecond timestamps never tie.
        var e = T.New(id, T.Chain(id, [Delay("z_first", 20), Delay("y_second", 30), T.Js("x_third")], T.Success(("z_first", "y_second"), ("y_second", "x_third"))), T.Pooled());
        var done = new TaskCompletionSource<RuleChainRunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(T.Msg("T", "{}"), Options.OnRuleChainCompleted((_, s) => done.TrySetResult(s)));
        var snap = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(["z_first", "y_second", "x_third"], snap.Logs.Select(l => l.Id));
        Assert.True(snap.Logs.Zip(snap.Logs.Skip(1)).All(p => p.First.StartTs <= p.Second.StartTs));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        T.Del(id);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Del took {sw.ElapsedMilliseconds}ms");
    }

    [Theory, MemberData(nameof(Scenarios))]
    public async Task JoinWaitsOnlyForTakenBranches(string name, string nodes, string edges, int temperature, string expected)
    {
        var id = "bj_" + name;
        var e = T.New(id, Build(id, nodes, edges), T.Pooled());
        var ends = new ConcurrentQueue<(string Node, RuleMsg Msg, Exception? Err, string Rel)>();
        var started = Environment.TickCount64;
        await e.OnMsgAndWaitAsync(T.Msg("TEST", $$"""{"temperature":{{temperature}}}""", T.Md(("originalKey", "v"))),
            Options.OnEnd((c, m, err, rel) => ends.Enqueue((c!.GetSelfId(), m, err, rel))));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        T.Del(id);
        // Exactly one completion, from the join, well before its 5s timeout.
        if (expected.StartsWith('@'))
        {
            // The Go DSL wires fork outputs with relation "default", which no node emits, so the
            // chain ends at each taken fork with the original message (Go asserts Success + data).
            Assert.Equal(expected[1..], string.Join(',', ends.Select(x => x.Node).Order()));
            Assert.All(ends, x => Assert.Equal((RelationTypes.Success, (Exception?)null, $$"""{"temperature":{{temperature}}}"""), (x.Rel, x.Err, x.Msg.GetData())));
            return;
        }
        Assert.True(ends.Count == 1, string.Join(" | ", ends.Select(x => $"{x.Node}/{x.Rel}/{x.Err?.Message}/{x.Msg.GetData()}")));
        var end = ends.Single();
        Assert.True(end.Node is "join_node" or "outer_join", $"{end.Node}/{end.Rel}/{end.Err?.Message}/{end.Msg.GetData()}");
        Assert.True(Environment.TickCount64 - started < 4000, "join waited for a branch that was never taken");
        Assert.Null(end.Err);
        Assert.Equal(RelationTypes.Success, end.Rel);
        Assert.Contains(end.Node, (string[])["join_node", "outer_join"]);
        var results = Assert.IsType<List<object?>>(GoJson.Parse(end.Msg.GetData()));
        var ids = results.Select(r => Str.ToString(Assert.IsType<Dict>(r)["nodeId"])).Order();
        Assert.Equal(expected, string.Join(',', ids));
        Assert.Equal("v", end.Msg.Metadata["originalKey"]);
    }
}
