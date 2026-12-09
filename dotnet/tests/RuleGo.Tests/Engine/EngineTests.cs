namespace RuleGo.Tests.Engine;

/// <summary>Port of engine/engine_test.go (part 1: execution, reload, debug, joins).</summary>
public class EngineTests
{
    internal const string RuleChainFile = """
{
  "ruleChain": { "id": "test01", "name": "testRuleChain01", "debugMode": true, "root": true, "disabled": false },
  "metadata": {
    "firstNodeIndex": 0,
    "nodes": [
      { "id": "s1", "additionalInfo": { "description": "", "layoutX": 0, "layoutY": 0 }, "type": "jsFilter", "name": "过滤", "debugMode": true,
        "configuration": { "jsScript": "return msg.temperature>10;" } },
      { "id": "s2", "additionalInfo": { "description": "", "layoutX": 0, "layoutY": 0 }, "type": "jsTransform", "name": "转换", "debugMode": true,
        "configuration": { "jsScript": "msgType='TEST_MSG_TYPE';var msg2={};\n  msg2['aa']=66\n return {'msg':msg,'metadata':metadata,'msgType':msgType};" } }
    ],
    "connections": [ { "fromId": "s1", "toId": "s2", "type": "True" } ]
  }
}
""";
    private const string UpdatedChain = """
{ "ruleChain": { "id":"test01", "name": "updateRuleChainFile" },
  "metadata": { "nodes": [
    { "id":"s1", "type": "jsFilter", "name": "过滤", "debugMode": true, "configuration": { "jsScript": "return msg.temperature>10;" } },
    { "id":"s3", "type": "jsTransform", "name": "转换2", "debugMode": true, "configuration": { "jsScript": "metadata['productType']='product02';msgType='TEST_MSG_TYPE'; return {'msg':msg,'metadata':metadata,'msgType':msgType};" } },
    { "id":"s4", "type": "jsTransform", "name": "转换4", "debugMode": true, "configuration": { "jsScript": "metadata['name']='productName'; return {'msg':msg,'metadata':metadata,'msgType':msgType};" } } ],
    "connections": [ { "fromId": "s1", "toId": "s3", "type": "True" }, { "fromId": "s3", "toId": "s4", "type": "Success" } ] } }
""";
    private const string ModifiedS2 = """
{ "id":"s2", "type": "jsTransform", "name": "转换", "debugMode": true, "configuration": { "jsScript": "metadata['test']='test02';\n metadata['index']=50;\n msgType='TEST_MSG_TYPE_MODIFY';\n  msg['aa']=66;\n return {'msg':msg,'metadata':metadata,'msgType':msgType};" } }
""";
    private static RuleMsg Temp(string type = "TELEMETRY_MSG", int t = 35) => T.Msg(type, $$"""{"temperature":{{t}}}""", T.Md(("productType", "test01")));

    [Theory, InlineData(""), InlineData("s2")]
    public async Task RuleChain_And_ChangeMetadataAndMsg(string modify)
    {
        var events = new ConcurrentQueue<(string Flow, string Node, RuleMsg Msg)>();
        var config = T.Config(c => c.OnDebug = (_, f, n, m, _, _) => events.Enqueue((f, n, m)));
        var e = T.New("rule01", RuleChainFile, config);
        if (modify.Length > 0) e.ReloadChild(modify, ModifiedS2);
        e.OnMsg(Temp());
        await T.Until(() => events.Count == 4);
        foreach (var (flow, node, m) in events)
            if (modify.Length > 0 && flow == FlowTypes.Out && node == modify)
            {
                Assert.Equal("50", m.Metadata["index"]);
                Assert.Equal("test02", m.Metadata["test"]);
                Assert.Equal("TEST_MSG_TYPE_MODIFY", m.Type);
            }
            else Assert.Equal("""{"temperature":35}""", m.GetData());
        T.Del("rule01");
    }

    [Fact]
    public async Task ReloadRuleChain()
    {
        var outs = new ConcurrentDictionary<string, string>();
        Config C() => T.Config(c => c.OnDebug = (_, f, n, m, _, _) => { if (f == FlowTypes.Out) outs[n] = m.Metadata["productType"]; });
        var id = T.Id();
        var e = T.New(id, RuleChainFile, C());
        e.OnMsg(Temp());
        await T.Until(() => outs.ContainsKey("s2"));
        Assert.Equal("test01", outs["s2"]);
        e.ReloadSelf(UpdatedChain, Options.WithConfig(C()));
        e.OnMsg(Temp());
        await T.Until(() => outs.ContainsKey("s3"));
        Assert.Equal("product02", outs["s3"]);
        T.Del(id);
    }

    [Fact]
    public async Task SubRuleChain()
    {
        var sub = 0;
        var config = T.Config(c => c.OnDebug = (chain, _, _, _, _, _) => { if (chain == "sub_chain_01") Interlocked.Exchange(ref sub, 1); });
        T.New("sub_chain_01", T.Rule("sub_chain.json"), config);
        var id = T.Id();
        var e = T.New(id, T.Rule("chain_has_sub_chain_node.json"), config);
        var results = new ConcurrentQueue<RuleMsg>();
        e.OnMsg(T.Msg("TEST_MSG_TYPE", "aa", T.Md(("productType", "productType01"), ("name1", "name1"))), Options.OnEnd((_, m, _, _) => results.Enqueue(m)));
        await T.Until(() => results.Count == 2);
        var root = results.Single(m => m.Type == "TEST_MSG_TYPE1");
        Assert.Equal("""{"aa":11}""", root.GetData());
        Assert.Equal("Modified by root chain", root.Metadata["test"]);
        var s = results.Single(m => m.Type != "TEST_MSG_TYPE1");
        Assert.Contains("""
"data":"{\"bb\":22}"
""".Trim(), s.GetData());
        Assert.Equal("Modified by sub chain", s.Metadata["test"]);
        Assert.Equal("Modified by sub chain node sub_s3", s.Metadata["test_s3"]);
        Assert.Equal(1, sub);
        T.Del(id); T.Del("sub_chain_01");
    }

    [Fact]
    public async Task RuleChainDebugMode()
    {
        int inTimes = 0, outTimes = 0;
        var config = T.Config(c => c.OnDebug = (_, f, _, _, _, _) =>
        {
            if (f == FlowTypes.In) Interlocked.Increment(ref inTimes);
            if (f == FlowTypes.Out) Interlocked.Increment(ref outTimes);
        });
        var id = T.Id();
        var e = T.New(id, T.Rule("test_debug_mode_chain.json"), config);
        async Task Check(int n)
        {
            inTimes = outTimes = 0;
            e.OnMsg(T.Msg("TEST_MSG_TYPE", "aa"));
            await Task.Delay(200);
            Assert.Equal((n, n), (inTimes, outTimes));
        }
        await Check(2);
        Assert.IsType<RuleNodeCtx>(e.RootRuleChainCtx!.GetNodeById(new("sub_s1"))).SelfDefinition.DebugMode = false;
        await Check(1);
        Assert.IsType<RuleNodeCtx>(e.RootRuleChainCtx!.GetNodeById(new("sub_s2"))).SelfDefinition.DebugMode = false;
        await Check(0);
        T.Del(id);
    }

    [Fact]
    public async Task NotDebugModel()
    {
        var debug = 0;
        var dsl = T.Rule("not_debug_mode_chain.json");
        var e = T.New(T.Id(), dsl, T.Config(c => c.OnDebug = (_, _, _, _, _, _) => Interlocked.Exchange(ref debug, 1)));
        var (m, err, _) = await T.Run(e, Temp("TEST_MSG_TYPE", 41));
        Assert.Equal("TEST_MSG_TYPE2", m.Type);
        Assert.Null(err);
        Assert.Equal(0, debug);
        e.ReloadSelf(dsl.Replace("\"debugMode\": false", "\"debugMode\": true"));
        e.OnMsg(Temp("TEST_MSG_TYPE", 41));
        await T.Until(() => debug == 1);
    }

    [Fact]
    public void GetNodeId()
    {
        var ctx = RuleChainCtx.Init(T.Config(), null, new JsonParser().DecodeRuleChain(RuleChainFile), null);
        Assert.NotNull(ctx.GetNodeById(new("s1")));
        Assert.Null(ctx.GetNodeById(new("s1", ComponentType.Chain)));
        Assert.Null(ctx.GetNodeById(new("node5")));
    }

    [Fact]
    public async Task MsgTypeSwitch()
    {
        var debug = 0;
        var e = T.New(T.Id(), T.Rule("chain_msg_type_switch.json"), T.Config(c => c.OnDebug = (_, _, _, _, _, _) => Interlocked.Increment(ref debug)));
        async Task Check(string type, int events, Action<RuleMsg>? assert = null)
        {
            debug = 0;
            var ends = new ConcurrentQueue<RuleMsg>();
            await e.OnMsgAndWaitAsync(Temp(type, 41), Options.OnEnd((_, m, _, _) => ends.Enqueue(m)));
            await T.Until(() => debug >= events);
            await Task.Delay(30);
            Assert.Equal(events, debug);
            foreach (var m in ends) assert?.Invoke(m);
        }
        await Check("TEST_MSG_TYPE1", 6);
        await Check("TEST_MSG_TYPE2", 4, m => { Assert.Equal("s4", m.Type); Assert.Equal("s4", m.Metadata["addFrom"]); });
        await Check("TEST_MSG_TYPE3", 4, m => { Assert.Equal("TEST_MSG_TYPE3", m.Type); Assert.Equal("Default", m.Metadata["addFrom"]); });
    }

    [Fact]
    public async Task WithContext()
    {
        foreach (var n in (INode[])[new UpperNode(), new TimeNode()])
            if (!RuleComponentRegistry.Default.GetComponents().ContainsKey(n.Type)) RuleComponentRegistry.Default.Register(n);
        T.New("test_context_chain", T.Rule("test_context_chain.json"));
        var e = T.New(T.Id(), T.Rule("test_context.json"));
        var msg = Temp("TEST_MSG_TYPE", 41);
        await Task.WhenAll(Enumerable.Range(0, 1000).Select(i => Task.Run(async () =>
        {
            var (m, err, _) = await T.Run(e, msg, Options.WithContext(Context.Background.WithValue(T.ShareKey, T.ShareValue + i)));
            Assert.Equal(T.ShareValue + i, m.Metadata[T.ShareKey]);
            Assert.Equal("TEST_MSG_TYPE", m.Type);
            Assert.Equal(T.AddShareValue, m.Metadata[T.AddShareKey]);
            Assert.Null(err);
        })));
    }

    [Fact]
    public void SpecifyId()
    {
        var pool = new RuleEnginePool();
        Assert.Equal("test01", pool.New("", RuleChainFile).Id);
        Assert.NotNull(pool.Get("test01"));
        var id = T.Id();
        Assert.Equal(id, pool.New(id, RuleChainFile).Id);
        Assert.NotNull(pool.Get(id));
        pool.Stop();
    }

    [Fact]
    public async Task OnMsgAndWait()
    {
        var debug = new ConcurrentDictionary<string, int>();
        var config = T.Config(c => c.OnDebug = (_, _, _, m, _, _) => debug.AddOrUpdate(m.Id, 1, (_, v) => v + 1));
        var e = T.New(T.Id(), T.Rule("test_wait.json"), config);
        T.New("sub_chain_02", T.Rule("sub_chain.json"), config);
        async Task<string> Check(string type, int ends, int events)
        {
            var count = 0; var data = "";
            var msg = Temp(type, 41);
            await e.OnMsgAndWaitAsync(msg, Options.OnEnd((_, m, _, _) => { data = m.GetData(); Interlocked.Increment(ref count); }));
            await T.Until(() => count >= ends, what: "ends");
            Assert.Equal(ends, count);
            await T.Until(() => debug.GetValueOrDefault(msg.Id) >= events, what: $"{events} debug events, got {debug.GetValueOrDefault(msg.Id)}");
            return data;
        }
        await Check("TEST_MSG_TYPE1", 2, 10);
        await Check("TEST_MSG_TYPE2", 1, 4);
        Assert.Equal("""{"temperature":41}""", await Check("TEST_MSG_TYPE3", 1, 2));
        T.Del(e.Id); T.Del("sub_chain_02");
    }

    [Fact]
    public async Task FunctionsNodeConcurrentMetadata()
    {
        var failures = 0;
        Components.Action.FunctionsNode.Functions.Register("modifyMetadata", (c, m) => { m.Metadata["aa"] = "aa"; m.Metadata["bb"] = "bb"; c.TellSuccess(m); });
        var config = T.Config(c => c.OnDebug = (_, f, _, m, _, _) =>
        {
            if (f != FlowTypes.Out) return;
            m.Metadata["aa"] = "aa";
            Thread.Sleep(5);
            m.Metadata["bb"] = "bb";
            if (m.Metadata["aa"] != "aa" || m.Metadata["bb"] != "bb") Interlocked.Increment(ref failures);
        });
        var e = T.New(T.Id(), T.Rule("test_functions_node.json"), config);
        var msg = Temp("TEST_MSG_TYPE1", 41);
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => e.OnMsgAndWaitAsync(msg)));
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task FunctionsNodeRelationTypeEmpty()
    {
        Components.Action.FunctionsNode.Functions.Register("tellNextRelationTypeEmpty", (c, m) => { m.Metadata["aa"] = "aa"; m.Metadata["bb"] = "bb"; c.TellNext(m, null!); });
        var (m, _, _) = await T.Run(T.New(T.Id(), T.Rule("test_functions_node2.json")), Temp("TEST_MSG_TYPE1", 41));
        Assert.Equal(("aa", "bb"), (m.Metadata["aa"], m.Metadata["bb"]));
    }

    [Fact]
    public async Task ExecuteNode()
    {
        const string id = "executeNode_rule01", id2 = "executeNode_rule02";
        var dsl = T.Rule("test_group_filter_node.json");
        var e = T.New(id, dsl);
        T.New(id2, dsl.Replace(id, id2));
        static RuleMsg M(int t) => T.Msg("TEST_MSG_TYPE1", $$"""{"temperature":{{t}},"humidity":90}""");
        Assert.Equal("true", (await T.Run(e, M(41))).Msg.Metadata["result"]);
        e.ReloadSelf(dsl.Replace("\"allMatches\": false", "\"allMatches\": true").Replace("test_group_filter_node", id));
        Assert.Equal("false", (await T.Run(e, M(41))).Msg.Metadata["result"]);
        Assert.Equal("true", (await T.Run(e, M(52))).Msg.Metadata["result"]);
        var results = new ConcurrentDictionary<string, (Exception? Err, string Relation)>();
        e.OnMsg(M(51), Options.OnEnd((c, m, _, _) =>
        {
            c!.TellNode(Context.Background, "aa", m, true, (_, _, err, r) => results["missingNode"] = (err, r), null);
            c.TellChainNode(Context.Background, id, "s1", m, true, (_, _, err, r) => results["self"] = (err, r), null);
            c.TellChainNode(Context.Background, "notfound", "s2", m, true, (_, _, err, r) => results["missingChain"] = (err, r), null);
            c.TellChainNode(Context.Background, id2, "s2", m, true, (_, _, err, r) => results["other"] = (err, r), null);
        }));
        await T.Until(() => results.Count == 4);
        Assert.Equal(RelationTypes.Failure, results["missingNode"].Relation);
        Assert.True(Errors.Is(results["missingNode"].Err, Errors.NodeNotFound));
        Assert.Equal(RelationTypes.True, results["self"].Relation);
        Assert.Equal("ruleChain id=notfound not found: rule chain not found", results["missingChain"].Err!.Message);
        Assert.Equal(RelationTypes.True, results["other"].Relation);
        T.Del(id); T.Del(id2);
    }

    [Fact]
    public async Task GroupFilterAllMatchesStress()
    {
        var e = T.New("group_all_true_stress", """
{"ruleChain": {"id": "group_all_true_stress", "name": "stress", "root": true}, "metadata": { "firstNodeIndex": 2, "nodes": [
 {"id": "s1", "type": "jsFilter", "configuration": {"jsScript": "return msg.temperature > 50;"}}, {"id": "s2", "type": "jsFilter", "configuration": {"jsScript": "return msg.humidity > 80;"}},
 {"id": "group1", "type": "groupFilter", "configuration": {"allMatches": true, "nodeIds": "s1,s2", "timeout": 10}},
 {"id": "s3", "type": "jsTransform", "configuration": {"jsScript": "metadata['result']='true';return {'msg':msg,'metadata':metadata,'msgType':msgType};"}},
 {"id": "s4", "type": "jsTransform", "configuration": {"jsScript": "metadata['result']='false';return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],
 "connections": [{"fromId": "group1", "toId": "s3", "type": "True"}, {"fromId": "group1", "toId": "s4", "type": "False"}]}}
""");
        for (var i = 0; i < 60; i++) Assert.Equal("true", (await T.Run(e, T.Msg("T", """{"temperature":51,"humidity":90}"""))).Msg.Metadata["result"]);
        T.Del("group_all_true_stress");
    }

    [Fact]
    public async Task TellNextNodePanic()
    {
        Components.Action.FunctionsNode.Functions.Register("panicFn", (System.Action<IRuleContext, RuleMsg>)((_, _) => throw new InvalidOperationException("boom")));
        var e = T.New("testPanicNode", T.Chain("testPanicNode", ["""{"id":"n1","type":"functions","configuration":{"functionName":"panicFn"}}"""], []), T.Config(c => c.Logger = null));
        var (_, err, r) = await T.Run(e, T.Msg("T", "{}"));
        Assert.Equal(RelationTypes.Failure, r);
        Assert.Contains("panic", err!.Message);
        T.Del("testPanicNode");
    }

    [Fact]
    public async Task BatchOnMsgAndWait()
    {
        var e = T.New(T.Id(), RuleChainFile);
        var ends = 0;
        for (var i = 0; i < 100_000; i++) await e.OnMsgAndWaitAsync(Temp(), Options.OnAllNodeCompleted(() => { }), Options.OnEnd((_, _, _, _) => Interlocked.Increment(ref ends)));
        Assert.Equal(100_000, ends);
    }

    [Fact]
    public async Task BatchOnMsgAndWaitMultipleOnEnd()
    {
        var e = T.New(T.Id(), T.Rule("chain_msg_type_switch.json"));
        for (var i = 0; i < 100; i++)
        {
            var n = 0;
            await e.OnMsgAndWaitAsync(Temp("TEST_MSG_TYPE1", 41), Options.OnEnd((_, _, _, _) => Interlocked.Increment(ref n)));
            Assert.Equal(2, n);
        }
    }

    [Fact]
    public async Task EngineLifecycle()
    {
        Assert.ThrowsAny<RuleGoException>(() => T.New("subChain01", ""));
        var sub = T.New("subChain01", T.Rule("sub_chain.json"));
        var e = T.New("testEngine", RuleChainFile);
        Assert.True(e.Initialized);
        static string Strip(string s) => s.Replace(" ", "").Replace("\n", "").Replace("\r", "");
        Assert.Equal(Strip(RuleChainFile), Strip(e.Dsl()!));
        Assert.Equal(Strip("""{"id":"s1","additionalInfo":{"description":"","layoutX":0,"layoutY":0},"type":"jsFilter","name":"过滤","debugMode":true,"configuration":{"jsScript":"return msg.temperature>10;"}}"""), Strip(e.NodeDsl(default, new("s1"))!));
        var s1 = Assert.IsType<RuleNodeCtx>(e.RootRuleChainCtx!.GetNodeById(new("s1")));
        Assert.Equal("过滤", s1.SelfDefinition.Name);
        Assert.Equal("return msg.temperature>10;", s1.SelfDefinition.Configuration!["jsScript"]);
        var chain = Assert.IsType<RuleChainCtx>(e.RootRuleChainCtx.GetNodeById(new("subChain01", ComponentType.Chain)));
        Assert.Equal("测试子规则链", chain.Definition.Info.Name);
        Assert.Same(chain, sub.RootRuleChainCtx);
        e.ReloadChild("s1", """{"Id":"s1","type":"jsFilter","name":"过滤-更改","debugMode":true,"configuration":{"jsScript":"return msg!='bb';"}}""");
        s1 = Assert.IsType<RuleNodeCtx>(e.RootRuleChainCtx.GetNodeById(new("s1")));
        Assert.Equal(("过滤-更改", "return msg!='bb';"), (s1.SelfDefinition.Name, s1.SelfDefinition.Configuration!["jsScript"]));
        sub.ReloadSelf(T.Rule("sub_chain.json").Replace("测试子规则链", "测试子规则链-更改"));
        Assert.Equal("测试子规则链-更改", ((RuleChainCtx)e.RootRuleChainCtx.GetNodeById(new("subChain01", ComponentType.Chain))!).Definition.Info.Name);
        Assert.Same(e, RuleEnginePool.Default.Get("testEngine"));
        var completed = 0;
        RuleMsg? created = null;
        e.OnMsg(Temp("TEST_MSG_TYPE1", 41), Options.OnEnd((c, _, _, _) => created = c!.NewMsg("TEST_MSG_TYPE2", new(), "test")), Options.OnAllNodeCompleted(() => Interlocked.Exchange(ref completed, 1)));
        await T.Until(() => completed == 1);
        Assert.Equal(("test", DataTypes.Json, "TEST_MSG_TYPE2"), (created!.GetData(), created.DataType, created.Type));
        T.Del("testEngine");
        Assert.Null(RuleEnginePool.Default.Get("testEngine"));
        Assert.False(e.Initialized);
        T.Del("subChain01");
    }

    [Fact]
    public async Task OnDebug()
    {
        var global = 0; var custom = 0; var bad = 0;
        void Check(string n, string f, string r)
        {
            if (f == FlowTypes.Out && ((n == "s1" && r != RelationTypes.True) || (n == "s2" && r != RelationTypes.Success))) Interlocked.Increment(ref bad);
        }
        var config = T.Pooled();
        config.OnDebug = (_, f, n, _, r, _) => { Check(n, f, r); Interlocked.Increment(ref global); };
        var e = T.New("testOnDebug", RuleChainFile, config);
        var snapshots = new ConcurrentQueue<(string Chain, string Self, RuleChainRunSnapshot S)>();
        var nodes = new ConcurrentQueue<(string Self, RuleNodeRunLog Log)>();
        for (var i = 0; i < 2; i++)
            e.OnMsg(Temp("TEST_MSG_TYPE1", 41), Options.OnRuleChainCompleted((c, s) => snapshots.Enqueue((c.RuleChain!.GetNodeId().Id, c.GetSelfId(), s))),
                Options.OnNodeCompleted((c, l) => nodes.Enqueue((c.GetSelfId(), l))),
                Options.OnNodeDebug((_, f, n, _, r, _) => { Check(n, f, r); Interlocked.Increment(ref custom); }));
        await T.Until(() => snapshots.Count == 2 && global == 8 && custom == 8);
        Assert.Equal(0, bad);
        foreach (var (chain, self, s) in snapshots)
        {
            Assert.Equal(("testOnDebug", "s1", 2), (chain, self, s.Logs.Count));
            Assert.Equal(RelationTypes.True, s.Logs.Single(l => l.Id == "s1").RelationType);
            Assert.Equal(RelationTypes.Success, s.Logs.Single(l => l.Id == "s2").RelationType);
        }
        Assert.All(nodes, n => Assert.Equal(n.Self, n.Log.Id));
        T.Del("testOnDebug");
    }

    [Fact]
    public async Task Reload_PicksUpProperties()
    {
        var config = T.Pooled();
        config.Properties["js"] = "return msg.temperature>10;";
        var e = T.New("testReload", """{"ruleChain":{"id":"testReload"},"metadata":{"nodes":[{"id":"s1","type":"jsFilter","configuration":{"jsScript":"${global.js}"}}]}}""", config);
        Assert.Equal(RelationTypes.True, (await T.Run(e, Temp("T", 41))).Relation);
        config.Properties["js"] = "return msg.temperature>70;";
        e.Reload(Options.WithConfig(config));
        Assert.Equal(RelationTypes.False, (await T.Run(e, Temp("T", 41))).Relation);
        T.Del("testReload");
    }

    [Fact]
    public async Task UseVars()
    {
        var dsl = """{"ruleChain":{"id":"testUseVars","configuration":{"vars":{"js":"return msg.temperature>10;"}}},"metadata":{"nodes":[{"id":"s1","type":"jsFilter","configuration":{"jsScript":"${vars.js}"}}]}}""";
        var e = T.New("testUseVars", dsl, T.Pooled());
        Assert.Equal(RelationTypes.True, (await T.Run(e, Temp("T", 41))).Relation);
        e.ReloadSelf(dsl.Replace("msg.temperature>10;", "msg.temperature>70;"));
        var all = await Task.WhenAll(Enumerable.Range(0, 400).Select(i => T.Run(e, Temp("T", i % 2 == 0 ? 21 : 41))));
        Assert.All(all, r => Assert.Equal(RelationTypes.False, r.Relation));
        T.Del("testUseVars");
    }

    [Fact]
    public async Task NoNodes()
    {
        var e = T.New("testNoNodes", """{"ruleChain":{"id":"testNoNodes","name":"x"}}""", T.Pooled());
        var completed = 0; Exception? err = null; var rel = "";
        await e.OnMsgAndWaitAsync(Temp(), Options.OnEnd((_, _, x, r) => (err, rel) = (x, r)), Options.OnAllNodeCompleted(() => completed++));
        Assert.Equal((RelationTypes.Failure, "the rule chain has no nodes", 1), (rel, err!.Message, completed));
        T.Del("testNoNodes");
    }

    [Fact]
    public async Task DoOnEnd()
    {
        Components.Action.FunctionsNode.Functions.Register("doEnd", (c, m) => { if (m.Metadata["productType"] == "test01") c.TellNext(m, RelationTypes.True); else c.DoOnEnd(m, null, RelationTypes.False); });
        var e = T.New("testDoOnEnd", T.Chain("testDoOnEnd", ["""{"id":"s1","type":"functions","debugMode":true,"configuration":{"functionName":"doEnd"}}""", """{"id":"s2","type":"log","debugMode":true,"configuration":{"jsScript":"return 'Incoming';"}}"""],
            [("s1", "s2", "True"), ("s1", "s2", "False")]), T.Pooled());
        foreach (var (product, relation, events) in new[] { ("test01", RelationTypes.Success, 5), ("test02", RelationTypes.False, 1) })
        {
            var n = 0;
            var (_, _, r) = await T.Run(e, T.Msg("T", "{}", T.Md(("productType", product))), Options.OnNodeDebug((_, _, _, _, _, _) => Interlocked.Increment(ref n)));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal((relation, events), (r, n));
        }
        T.Del("testDoOnEnd");
    }

    [Fact]
    public async Task JoinNode_Basic_And_Concurrent()
    {
        var e = T.New("testJoinNode", T.Rule("test_join_node.json"), T.Pooled());
        var r = await T.Run(e, T.Msg("T", """{"temperature":41,"humidity":90}"""));
        Assert.Equal(RelationTypes.Success, r.Relation);
        var list = Assert.IsType<List<object?>>(GoJson.Parse(r.Msg.GetData()));
        Assert.Equal(2, list.Select(x => ((Dict)x!)["nodeId"]).Distinct().Count());
        var ok = 0;
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => e.OnMsgAndWaitAsync(T.Msg("T", $$"""{"temperature":{{40 + i}},"humidity":90}"""), Options.OnEnd((_, m, _, rel) =>
        {
            if (rel == RelationTypes.Success && ((List<object?>)GoJson.Parse(m.GetData())!).Count == 2) Interlocked.Increment(ref ok);
        }))));
        Assert.Equal(10, ok);
        T.Del("testJoinNode");
    }

    [Fact]
    public async Task JoinNode_SingleParent()
    {
        var e = T.New("singleParentJoinTest", T.Chain("singleParentJoin", [T.Js("node_transform", "msg.single='single_value'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"), """{"id":"node_join","type":"join","configuration":{"timeout":1}}"""], T.Success(("node_transform", "node_join"))), T.Pooled());
        var r = await T.Run(e, T.Msg("T", """{"test":"data"}"""));
        Assert.Equal(RelationTypes.Success, r.Relation);
        var item = (Dict)Assert.Single(Assert.IsType<List<object?>>(GoJson.Parse(r.Msg.GetData())))!;
        Assert.Equal("node_transform", item["nodeId"]);
        Assert.Equal("single_value", ((Dict)GoJson.Parse((string)((Dict)item["msg"]!)["data"]!)!)["single"]);
        T.Del("singleParentJoinTest");
    }

    [Fact]
    public async Task JoinNode_Timeout()
    {
        const string pass = "return {'msg':msg,'metadata':metadata,'msgType':msgType};";
        var e = T.New("timeoutJoinTest", T.Chain("timeoutJoin", [T.Js("node_split", pass), """{"id":"node_delay","type":"delay","configuration":{"periodInSeconds":3}}""", T.Js("node_immediate", pass), """{"id":"node_join","type":"join","configuration":{"timeout":1}}"""],
            T.Success(("node_split", "node_delay"), ("node_split", "node_immediate"), ("node_delay", "node_join"), ("node_immediate", "node_join"))), T.Pooled());
        var start = Environment.TickCount64;
        var (_, err, rel) = await T.Run(e, T.Msg("T", """{"test":"timeout"}"""));
        Assert.Equal(RelationTypes.Failure, rel);
        Assert.Contains("context deadline exceeded", err!.Message);
        Assert.InRange(Environment.TickCount64 - start, 900, 1500);
        T.Del("timeoutJoinTest");
    }

    [Fact]
    public async Task JoinNode_MultiBranch()
    {
        var e = T.New("multiBranchJoinTest", T.Rule("test_join_multi_branch.json"), T.Pooled());
        var hits = new ConcurrentQueue<(string Rel, Exception? Err)>();
        e.OnMsg(T.Msg("HIGH_TEMP_TEST", """{"temperature":60,"humidity":70}"""), Options.OnEnd((c, _, err, r) => { if (c!.GetSelfId() == "node_7") hits.Enqueue((r, err)); }));
        await T.Until(() => hits.Count == 1);
        Assert.Equal([(RelationTypes.Success, null)], hits);
        T.Del("multiBranchJoinTest");
    }

    [Fact]
    public void Disabled()
    {
        var e = T.New("testDisabled1", RuleChainFile, T.Pooled());
        var off = RuleChainFile.Replace("\"disabled\": false", "\"disabled\": true");
        Assert.Same(Errors.EngineDisabled, Assert.ThrowsAny<RuleGoException>(() => e.ReloadSelf(off)));
        e.ReloadSelf(RuleChainFile);
        e.Reload();
        Assert.Same(Errors.EngineDisabled, Assert.ThrowsAny<RuleGoException>(() => T.New("testDisabled2", off)));
        T.Del("testDisabled1");
    }

    [Fact]
    public async Task MetadataCopyOnWrite_Isolation()
    {
        static string Tr(int n) => T.Js($"transform{n}", $"metadata.node{n}_processed = 'true'; metadata.timestamp{n} = Date.now(); return {{'msg':msg,'metadata':metadata,'msgType':msgType}};");
        var id = T.Id();
        var e = T.New(id, T.Chain("cow", ["""{"id":"filter1","type":"jsFilter","configuration":{"jsScript":"return true;"}}""", Tr(1), Tr(2), Tr(3)], [("filter1", "transform1", "True"), ("filter1", "transform2", "True"), ("filter1", "transform3", "True")]), T.Pooled());
        int processed = 0, errors = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(g => Task.Run(async () =>
        {
            for (var j = 0; j < 20; j++)
            {
                var md = T.Md([.. Enumerable.Range(0, 100).Select(k => ($"key_{k}", $"value_{g}_{j}_{k}"))]);
                md["goroutineID"] = g.ToString(); md["messageIndex"] = j.ToString();
                await e.OnMsgAndWaitAsync(T.Msg("T", """{"test":"data"}""", md), Options.OnEnd((_, m, err, _) =>
                {
                    Interlocked.Increment(ref processed);
                    var marks = Enumerable.Range(1, 3).Count(n => m.Metadata[$"node{n}_processed"] == "true");
                    if (m.Metadata["goroutineID"] != g.ToString() || m.Metadata["messageIndex"] != j.ToString() || marks != 1 || err is not null) Interlocked.Increment(ref errors);
                }));
            }
        })));
        Assert.Equal((0, 3000), (errors, processed));
        T.Del(id);
    }

    [Fact]
    public async Task MetadataIsolationInMultipleNodes()
    {
        var outs = new ConcurrentDictionary<string, RuleMsg>();
        static string B(int n) => T.Js($"branch{n}", $"metadata.branch = 'branch{n}'; metadata.branch{n}_data = 'data{n}'; return {{'msg':msg,'metadata':metadata,'msgType':'BRANCH{n}'}};");
        var id = T.Id();
        var e = T.New(id, T.Chain("iso", ["""{"id":"fork","type":"jsFilter","configuration":{"jsScript":"return true;"}}""", B(1), B(2)], [("fork", "branch1", "True"), ("fork", "branch2", "True")], ",\"debugMode\":true"),
            T.Config(c => c.OnDebug = (_, f, n, m, _, _) => { if (f == FlowTypes.Out) outs[n] = m; }));
        await e.OnMsgAndWaitAsync(T.Msg("T", "{}", T.Md(("original_key", "original_value"), ("shared_key", "shared_value"))));
        await T.Until(() => outs.ContainsKey("branch1") && outs.ContainsKey("branch2"));
        for (var n = 1; n <= 2; n++)
        {
            var m = outs[$"branch{n}"];
            Assert.Equal(($"BRANCH{n}", $"branch{n}", $"data{n}", "", "original_value", "shared_value"),
                (m.Type, m.Metadata["branch"], m.Metadata[$"branch{n}_data"], m.Metadata[$"branch{3 - n}_data"], m.Metadata["original_key"], m.Metadata["shared_key"]));
        }
        T.Del(id);
    }

    [Theory, InlineData(2, "success", "GROUP_SUCCESS", 1), InlineData(3, "failure", "GROUP_FAILURE", 1), InlineData(2, "success", "GROUP_SUCCESS", 50)]
    public async Task GroupActionNodeIntegration(int matchNum, string expected, string type, int messages)
    {
        var f = Components.Action.FunctionsNode.Functions;
        f.Register("processTemperature", (c, m) => { m.Metadata["tempProcessed"] = "true"; c.TellSuccess(m); });
        f.Register("processHumidity", (c, m) => { m.Metadata["humidityProcessed"] = "true"; c.TellSuccess(m); });
        f.Register("processPressure", async (c, m) => { await Task.Delay(10); await c.TellFailure(m, new RuleGoException("pressure sensor failed")); });
        static string Fn(string id, string fn) => "{\"id\":\"" + id + "\",\"type\":\"functions\",\"configuration\":{\"functionName\":\"" + fn + "\"}}";
        var id = T.Id();
        var e = T.New(id, T.Chain("grp", ["{\"id\":\"g\",\"type\":\"groupAction\",\"configuration\":{\"matchRelationType\":\"Success\",\"matchNum\":" + matchNum + ",\"nodeIds\":\"t,h,p\",\"timeout\":10}}",
            Fn("t", "processTemperature"), Fn("h", "processHumidity"), Fn("p", "processPressure"),
            T.Js("ok", "metadata['groupResult']='success'; return {'msg':msg,'metadata':metadata,'msgType':'GROUP_SUCCESS'};"),
            T.Js("bad", "metadata['groupResult']='failure'; return {'msg':msg,'metadata':metadata,'msgType':'GROUP_FAILURE'};")], [("g", "ok", "Success"), ("g", "bad", "Failure")]));
        var all = await Task.WhenAll(Enumerable.Range(0, messages).Select(i => T.Run(e, T.Msg("SENSOR_DATA", $$"""{"temperature":{{20 + i}}}"""))));
        Assert.All(all, r => { Assert.Null(r.Err); Assert.Equal((expected, type), (r.Msg.Metadata["groupResult"], r.Msg.Type)); });
        T.Del(id);
    }

    [Fact]
    public void AliasIntegration()
    {
        var reg = RuleComponentRegistry.Default;
        reg.RegisterAlias("jsFilter", "js_filter", "javascriptFilter");
        reg.RegisterAlias("jsTransform", "js_transform", "javascriptTransform");
        try
        {
            var ctx = RuleChainCtx.Init(T.Config(), null, new JsonParser().DecodeRuleChain("""
{"ruleChain":{"id":"a"},"metadata":{"nodes":[{"id":"n1","type":"js_filter","configuration":{"jsScript":"return true;"}},{"id":"n2","type":"js_transform","configuration":{"jsScript":"return msg;"}},
{"id":"n3","type":"jsFilter","configuration":{"jsScript":"return true;"}},{"id":"n4","type":"javascriptFilter","configuration":{"jsScript":"return true;"}}]}}
"""), null);
            var n1 = Assert.IsType<RuleNodeCtx>(ctx.GetNodeById(new("n1")));
            Assert.Equal(("js_filter", "jsFilter"), (n1.SelfDefinition.Type, n1.Type));
            Assert.Equal(["jsTransform", "jsFilter", "jsFilter"], new[] { "n2", "n3", "n4" }.Select(i => ctx.GetNodeById(new(i))!.Type));
            Assert.Equal("jsFilter", reg.NewNode("js_filter").Type);
            Assert.Equal("jsTransform", reg.NewNode("javascriptTransform").Type);
            reg.RegisterAlias("log", "logAlias");
            var def = new RuleNode { Id = "log_node", Type = "logAlias" };
            Assert.NotNull(RuleNodeCtx.Init(T.Config(), null, null, def));
            reg.Unregister("logAlias");
            Assert.ThrowsAny<RuleGoException>(() => RuleNodeCtx.Init(T.Config(), null, null, def));
        }
        finally { foreach (var a in (string[])["js_filter", "javascriptFilter", "js_transform", "javascriptTransform"]) reg.Unregister(a); }
    }
}
