using RuleGo.Components.Action;
namespace RuleGo.Tests.Engine;

/// <summary>Ported from rule_context_test.go, chain_test.go, pool_test.go and registry_test.go.</summary>
public class RuleContextTests
{
    private const string TwoNodes = """
        {"ruleChain":{"id":"rule01","debugMode":true,"root":true},"metadata":{"nodes":[
          {"id":"s1","type":"jsFilter","debugMode":true,"configuration":{"jsScript":"return msg.temperature>10;"}},
          {"id":"s2","type":"jsTransform","debugMode":true,"configuration":{"jsScript":"metadata['test']='test02';msgType='TEST_MSG_TYPE2';return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],
          "connections":[{"fromId":"s1","toId":"s2","type":"True"}]}}
        """;
    private static RuleMsg Msg(string data = """{"temperature":41,"humidity":90}""") => T.Msg("TEST_MSG_TYPE1", data, T.Md(("productType", "test01")));
    private static string Fn(string id, string f) => $$$"""{"id":"{{{id}}}","type":"functions","configuration":{"functionName":"{{{f}}}"}}""";

    [Fact]
    public void Cache_GlobalAndChainAreIsolated()
    {
        var e = T.New(T.Id(), TwoNodes);
        var (global, chain) = (e.RootRuleContext!.GlobalCache!, e.RootRuleContext.ChainCache!);
        global.Set("key1", "value1", "1m");
        Assert.Equal("value1", global.Get("key1"));
        global.Delete("key1");
        Assert.ThrowsAny<RuleGoException>(() => global.Get("key1"));
        chain.Set("key2", "v", "1m");
        Assert.True(chain.Has("key2"));
        Assert.False(chain.Has("key3"));
        global.Set("same", "g", "1m");
        chain.Set("same", "c", "1m");
        Assert.Equal(("g", "c"), (global.Get("same"), chain.Get("same")));
        global.Delete("same");
        Assert.Equal("c", chain.Get("same"));
        T.Del(e.Id);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task EndNodeDecidesOnEndCount(bool withEnd, int expected)
    {
        var dsl = T.Chain("e", ["""{"id":"s1","type":"jsFilter","configuration":{"jsScript":"return msg.temperature>10;"}}""", T.Js("s2"), T.Js("s3"), .. withEnd ? ["""{"id":"end1","type":"end"}"""] : Array.Empty<string>()],
            [("s1", "s2", "True"), ("s1", "s3", "True"), .. withEnd ? [("s2", "end1", "Success")] : Array.Empty<(string, string, string)>()]);
        var e = T.New(T.Id(), dsl);
        var count = 0;
        await e.OnMsgAndWaitAsync(Msg(), Options.OnEnd((_, _, _, r) => { Assert.Equal("Success", r); Interlocked.Increment(ref count); }));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(expected, count);
        T.Del(e.Id);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task OnEndWithFailure(bool flag, int expected)
    {
        var dsl = T.Chain("e", ["""{"id":"s1","type":"jsFilter","configuration":{"jsScript":"throw 'error';"}}""", """{"id":"end1","type":"end"}"""], [("s1", "end1", "True")]);
        var e = T.New(T.Id(), dsl, T.Config(c => c.OnEndWithFailure = flag));
        var count = 0;
        await e.OnMsgAndWaitAsync(Msg(), Options.OnEnd((_, _, _, r) => { Assert.Equal("Failure", r); Interlocked.Increment(ref count); }));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(expected, count);
        T.Del(e.Id);
    }

    private static async Task Counts(IRuleEngine e, int expected, params RuleContextOption[] opts)
    {
        var n = 0;
        await e.OnMsgAndWaitAsync(Msg(), [.. opts, Options.OnNodeDebug((_, _, _, _, _, _) => Interlocked.Increment(ref n))]);
        await Task.Delay(60);
        Assert.Equal(expected, n);
        n = 0;
        e.OnMsg(Msg(), [.. opts, Options.OnNodeDebug((_, _, _, _, _, _) => Interlocked.Increment(ref n))]);
        await Task.Delay(100);
        Assert.Equal(expected, n);
    }

    [Fact]
    public async Task StartNode_TellNext_DebugMode_SkipTellNext()
    {
        var e = T.New(T.Id(), TwoNodes, T.Pooled());
        await Counts(e, 4);
        await Counts(e, 2, Options.StartNode("s2"));
        await Counts(e, 3, Options.TellNext("s1", "True"));
        await Counts(e, 1, Options.TellNext("s2", "Success"));
        await Counts(e, 4, Options.DebugMode(true));
        await Counts(e, 0, Options.DebugMode(false));
        await Counts(e, 4, Options.StartNode("s1"));
        await Counts(e, 2, Options.StartNode("s1"), Options.SkipTellNext());
        await Counts(e, 2, Options.StartNode("s2"), Options.SkipTellNext());
        var (_, err, _) = await T.Run(e, Msg(), Options.StartNode("notFound"));
        Assert.Equal("SetExecuteNodes node id=notFound not found: node not found", err!.Message);
        Assert.ThrowsAny<Exception>(() => e.ReloadChild("s1", ""));
        Assert.ThrowsAny<Exception>(() => e.ReloadChild("", "{"));
        T.Del(e.Id);
    }

    [Fact]
    public async Task ContextCancellationReachesNodes()
    {
        FunctionsNode.Functions.Register("rcCancel", async ValueTask (c, m) =>
        {
            try { await Task.Delay(2000, c.Context.Token); await c.TellSuccess(m); }
            catch (OperationCanceledException) { await c.TellFailure(m, c.Context.Err); }
        });
        var e = T.New(T.Id(), T.Chain("c", [Fn("s1", "rcCancel")], []), T.Pooled());
        using var h = Context.Background.WithCancel();
        var run = T.Run(e, Msg(), Options.WithContext(h.Context));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        h.Cancel();
        Assert.Contains("canceled", (await run).Err!.Message);
        T.Del(e.Id);
    }

    [Fact]
    public async Task ErrorMsgMetadata()
    {
        FunctionsNode.Functions.Register("rcFail", (c, m) => { c.TellFailure(m, new RuleGoException("boom")); });
        FunctionsNode.Functions.Register("rcOk", (c, m) => { c.TellSuccess(m); });
        var fail = T.New(T.Id(), T.Chain("f", [Fn("n1", "rcFail"), Fn("n2", "rcOk")], [("n1", "n2", "Failure")]));
        Assert.Equal("boom", (await T.Run(fail, Msg())).Msg.Metadata.GetValue("errorMsg"));
        var ok = T.New(T.Id(), T.Chain("o", [Fn("n1", "rcOk"), Fn("n2", "rcOk")], T.Success(("n1", "n2"))));
        Assert.Equal("", (await T.Run(ok, Msg())).Msg.Metadata.GetValue("errorMsg"));
        T.Del(fail.Id);
        T.Del(ok.Id);
    }

    [Fact]
    public async Task EndErrorNamesChainAndNode_MetadataKeepsRawError()
    {
        var e = T.New("errLoc", T.Chain("errLoc", [T.Js("bad", "null.x; return {'msg':msg,'metadata':metadata,'msgType':msgType};")], []), T.Pooled());
        var (m, err, _) = await T.Run(e, Msg());
        Assert.Contains("chain=errLoc node=bad", err!.Message);
        Assert.DoesNotContain("chain=", m.Metadata.GetValue("errorMsg"));
        Assert.Contains("TypeError", m.Metadata.GetValue("errorMsg"));
        T.Del("errLoc");
    }

    [Fact]
    public async Task CrossChainDebugInherit()
    {
        FunctionsNode.Functions.Register("rcCross", (c, m) => { c.TellChainNode(c.Context, "ccSub", "subNode", m, true, (_, m2, e, rt) => { if (e is not null) c.TellFailure(m2, e); else c.TellNext(m2, rt); }, null); });
        var subIn = 0;
        var config = T.Config(c => { c.Logger = null; c.OnDebug = (chain, flow, _, _, _, _) => { if (chain == "ccSub" && flow == "IN") Interlocked.Increment(ref subIn); }; });
        T.New("ccSub", T.Chain("ccSub", ["""{"id":"subNode","type":"log","configuration":{"jsScript":"return 'sub out';"}}"""], []), config);
        var e = T.New("ccMain", T.Chain("ccMain", [Fn("m1", "rcCross")], []), config);
        await T.Run(e, Msg());
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, subIn);
        await T.Run(e, Msg(), Options.DebugMode(true));
        await T.Until(() => subIn > 0);
        T.Del("ccMain");
        T.Del("ccSub");
    }

    private sealed class ListLogger : ILogger
    {
        public readonly List<string> Lines = [];
        public void Log(LogLevel level, string message) { lock (Lines) Lines.Add(message); }
    }

    [Theory]
    [InlineData("", 1, true)]
    [InlineData("console", 0, true)]
    [InlineData("logger", 1, false)]
    [InlineData("Console", 0, true)]
    public async Task LogNodeOutputTo(string to, int lines, bool events)
    {
        var logger = new ListLogger();
        var logs = 0;
        var id = "logOut" + to;
        var e = T.New(id, T.Chain(id, [$$$"""{"id":"n1","type":"log","configuration":{"jsScript":"return 'out-to-test';"{{{(to.Length > 0 ? $",\"outputTo\":\"{to}\"" : "")}}}}}"""], []),
            T.Config(c => { c.Logger = logger; c.OnDebug = (_, flow, _, _, _, _) => { if (flow.Equals("Log", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref logs); }; }));
        await e.OnMsgAndWaitAsync(Msg());
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var mine = logger.Lines.Where(l => l.Contains("out-to-test")).ToList();
        Assert.Equal(lines, mine.Count);
        if (lines > 0) Assert.Contains($"[chain={id} node=n1] out-to-test", mine[0]);
        Assert.Equal(events, logs > 0);
        T.Del(id);
    }

    [Fact]
    public async Task LinearChainTraversal()
    {
        var count = 0;
        FunctionsNode.Functions.Register("rcCount", (c, m) => { Interlocked.Increment(ref count); c.TellSuccess(m); });
        var e = T.New(T.Id(), T.Chain("t", Enumerable.Range(0, 200).Select(i => Fn("n" + i, "rcCount")), Enumerable.Range(0, 199).Select(i => ($"n{i}", $"n{i + 1}", "Success"))), T.Pooled());
        await e.OnMsgAndWaitAsync(Msg()).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(200, count);
        count = 0;
        await T.Run(e, Msg());
        Assert.Equal(200, count);
        T.Del(e.Id);
    }

    // ---- restore ----
    private static async Task<(Dictionary<string, RuleNodeRunLog> Logs, List<RuleMsg> Ends)> Restore(string file, string data, params RuleContextOption[] opts)
    {
        var e = new RuleEnginePool().New(T.Id(), T.Rule(file), Options.WithConfig(T.Pooled()));
        var done = new TaskCompletionSource<RuleChainRunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new List<RuleMsg>();
        e.OnMsg(T.Msg("TEST_MSG_TYPE", data), [.. opts, Options.OnRuleChainCompleted((_, s) => done.TrySetResult(s)), Options.OnEnd((_, m, _, _) => { lock (ends) ends.Add(m); })]);
        var snap = await done.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await Task.Delay(50);
        return (snap.Logs.ToDictionary(l => l.Id), ends);
    }

    [Fact]
    public async Task RestoreFromMultipleBranches()
    {
        var (logs, ends) = await Restore("test_restore_complex.json", "{}", Options.RestoreNodes(NodeRequest.Execute("node_c1"), NodeRequest.Execute("node_c2")));
        Assert.Equal("executed", Assert.Single(ends).Metadata.GetValue("f"));
        foreach (var n in (string[])["node_c1", "node_c2", "node_d", "node_e", "node_f"]) Assert.Contains(n, logs.Keys);
        Assert.DoesNotContain("node_b1", logs.Keys);
        Assert.DoesNotContain("node_b2", logs.Keys);
        (logs, ends) = await Restore("test_restore_complex.json", "{}", Options.StartNode("node_c1", "node_c2"));
        Assert.Equal("executed", Assert.Single(ends).Metadata.GetValue("f"));
        Assert.Contains("node_d", logs.Keys);
    }

    [Fact]
    public async Task StartNodeInTheMiddle()
    {
        var (logs, ends) = await Restore("test_restore_complex.json", """{"from":"inputMsg"}""", Options.StartNode("node_e"));
        Assert.Equal(("executed", """{"from":"inputMsg"}"""), (ends[0].Metadata.GetValue("f"), ends[0].GetData()));
        Assert.True(logs.ContainsKey("node_e") && logs.ContainsKey("node_f") && !logs.ContainsKey("node_d"));
    }

    [Fact]
    public async Task RestoreForkNoJoin()
    {
        var (logs, ends) = await Restore("test_restore_fork_no_join.json", "{}", Options.RestoreNodes(NodeRequest.Execute("node_b1"), NodeRequest.Execute("node_b2")));
        Assert.Equal(2, ends.Count);
        foreach (var n in (string[])["node_b1", "node_c1", "node_b2", "node_c2"]) Assert.Contains(n, logs.Keys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreExecuteNext(bool tellNext)
    {
        var (logs, _) = await Restore("test_restore_complex.json", "{}", tellNext ? Options.TellNext("node_a", "Success") : Options.RestoreNodes(NodeRequest.ExecuteNext("node_a", "Success")));
        foreach (var n in (string[])["node_b1", "node_b2", "node_c1", "node_d"]) Assert.Contains(n, logs.Keys);
        if (logs.TryGetValue("node_a", out var a)) Assert.True(a.InMsg.Id.Length == 0 && a.OutMsg.Id.Length > 0);
    }

    [Fact]
    public async Task PartialRestore_And_DifferentMessages()
    {
        var (logs, _) = await Restore("test_restore_complex.json", "{}", Options.RestoreNodes(NodeRequest.Execute("node_c1")));
        Assert.True(logs.ContainsKey("node_c1") && logs.ContainsKey("node_d"));
        foreach (var n in (string[])["node_e", "node_f", "node_c2", "node_b1", "node_b2"]) Assert.DoesNotContain(n, logs.Keys);

        (logs, _) = await Restore("test_restore_complex.json", "{}", Options.RestoreNodes(
            NodeRequest.Execute("node_b1", T.Msg("MSG_B1", """{"source":"b1"}""")), NodeRequest.Execute("node_b2", T.Msg("MSG_B2", """{"source":"b2"}"""))));
        Assert.Equal(("MSG_B1", """{"source":"b1"}"""), (logs["node_b1"].InMsg.Type, logs["node_b1"].InMsg.GetData()));
        Assert.Equal(("MSG_B2", """{"source":"b2"}""", "Success"), (logs["node_b2"].InMsg.Type, logs["node_b2"].InMsg.GetData(), logs["node_b2"].RelationType));
        Assert.Contains("node_d", logs.Keys);
    }

    // ---- chain ctx ----
    private static RuleChainCtx Ctx(string dsl) { var c = T.Config(); return RuleChainCtx.Init(c, null, c.Parser!.DecodeRuleChain(dsl), null); }
    private static string Filters(string[] nodes, params (string, string)[] edges) => T.Chain("c", nodes.Select(n => $$"""{"id":"{{n}}","type":"jsFilter"}"""), edges.Select(e => (e.Item1, e.Item2, "True")));

    [Fact]
    public void ChainCtx_Basics()
    {
        var ctx = Ctx(Filters(["s1", "s2"], ("s1", "s2")));
        Assert.Equal("not support this method", Assert.Throws<NotSupportedException>(() => ctx.New()).Message);
        Assert.Equal("nodeType:notFound for id:node0 new error:component not found. componentType=notFound",
            Assert.ThrowsAny<RuleGoException>(() => ctx.ReloadSelf("""{"ruleChain":{},"metadata":{"nodes":[{"type":"notFound"}]}}""")).Message);
        ctx.ReloadChild(default, "");
        var dsl = """{"ruleChain":{"id":"t","configuration":{"vars":{"ip":"127.0.0.1"}}},"metadata":{"nodes":[{"id":"s1","type":"groupFilter","configuration":{"nodeIds":"${vars.ip}"}}]}}""";
        ctx = Ctx(dsl);
        string NodeIds() => string.Join(',', Assert.IsType<Components.Filter.GroupFilterNode>(((RuleNodeCtx)ctx.GetNodeById(new("s1"))!).Node).NodeIdList);
        Assert.Equal("127.0.0.1", NodeIds());
        ctx.GetNodeById(new("s1"))!.ReloadSelf("""{"id":"s1","type":"groupFilter","configuration":{"nodeIds":"${vars.ip}"}}""");
        Assert.Equal("127.0.0.1", NodeIds());
        ctx.ReloadSelf(dsl.Replace("127.0.0.1", "192.168.1.1"));
        Assert.Equal("192.168.1.1", NodeIds());
    }

    /// <summary>Go engine/node_test.go TestNodeCtx: init errors, self reload and ${global}/${vars} substitution.
    /// Go's ReloadChild panic on a node ctx has no counterpart: .NET node contexts have no ReloadChild member.</summary>
    [Fact]
    public void NodeCtx_InitErrors_ReloadSelf_Variables()
    {
        var cfg = T.Config();
        Assert.Equal("nodeType:notFound for id:s1 new error:component not found. componentType=notFound",
            Assert.ThrowsAny<RuleGoException>(() => RuleNodeCtx.Init(cfg, null, null, new RuleNode { Id = "s1", Type = "notFound" })).Message);
        Assert.ThrowsAny<Exception>(() => RuleNodeCtx.Init(cfg, null, null, new RuleNode { Id = "s1", Type = "dbClient", Configuration = new() { ["sql"] = "" } }));
        var ctx = RuleNodeCtx.Init(cfg, null, null, new RuleNode { Id = "s1", Type = "log" });
        ctx.ReloadSelf("""{"id":"s2","type":"jsFilter"}""");
        Assert.Equal(("jsFilter", "s2"), (ctx.SelfDefinition.Type, ctx.SelfDefinition.Id));
        Assert.ThrowsAny<Exception>(() => ctx.ReloadSelf("{"));

        string Ids(RuleChainCtx? chain, string ids) =>
            string.Join(',', Assert.IsType<Components.Filter.GroupFilterNode>(RuleNodeCtx.Init(cfg, chain, null, new RuleNode { Id = "g", Type = "groupFilter", Configuration = new() { ["nodeIds"] = ids } }).Node).NodeIdList);
        Assert.Equal("${global.name}", Ids(null, "${global.name}"));
        cfg.Properties.PutValue("name", "lala");
        Assert.Equal("lala", Ids(null, "${global.name}"));
        var chainCtx = RuleChainCtx.Init(cfg, null, cfg.Parser!.DecodeRuleChain("""{"ruleChain":{"id":"test01","root":true,"configuration":{"vars":{"ip":"127.0.0.1"}}},"metadata":{"nodes":[]}}"""), null);
        Assert.Equal("lala,127.0.0.1", Ids(chainCtx, "${global.name},${vars.ip}"));
        cfg.Properties = new();
        Assert.Equal("${global.name}", Ids(null, "${global.name}"));
    }

    [Fact]
    public void Lca()
    {
        Assert.Null(Ctx(Filters(["a"])).GetLca(new("nonexistent")));
        Assert.Null(Ctx(Filters(["a"])).GetLca(new("a")));
        Assert.Equal("a", Ctx(Filters(["a", "b"], ("a", "b"))).GetLca(new("b"))!.Value.Id);
        var diamond = Ctx(Filters(["root", "p1", "p2", "child"], ("root", "p1"), ("root", "p2"), ("p1", "child"), ("p2", "child")));
        for (var i = 0; i < 5; i++) Assert.Equal("root", diamond.GetLca(new("child"))!.Value.Id);
        Assert.Equal("root", Ctx(Filters(["root", "a", "b", "a1", "a2", "b1", "t"], ("root", "a"), ("root", "b"), ("a", "a1"), ("a", "a2"), ("b", "b1"), ("a1", "t"), ("a2", "t"), ("b1", "t"))).GetLca(new("t"))!.Value.Id);
        Assert.Null(Ctx(Filters(["i1", "i2", "c"], ("i1", "c"), ("i2", "c"))).GetLca(new("c")));
        Assert.Equal("node_2", Ctx(T.Rule("test_conditional_branch_join.json")).GetLca(new("node_4"))!.Value.Id);
        Assert.Equal("node_13", Ctx(T.Rule("test_complex_join.json")).GetLca(new("node_7"))!.Value.Id);
    }

    [Fact]
    public void ReloadRefreshesTopology()
    {
        var ctx = Ctx(Filters(["a", "b"], ("a", "b")));
        Assert.False(ctx.HasEndNode);
        Assert.NotNull(ctx.GetParentNodeIds(new("b")));
        ctx.ReloadSelf(T.Chain("c", ["""{"id":"a","type":"jsFilter"}""", """{"id":"c","type":"jsFilter"}""", """{"id":"e","type":"end"}"""], T.Success(("a", "c"), ("c", "e"))));
        Assert.True(ctx.HasEndNode);
        Assert.Equal("a", ctx.GetParentNodeIds(new("c"))![0].Id);
        Assert.Null(ctx.GetParentNodeIds(new("b")));
        Assert.NotNull(ctx.GetLca(new("c")));
    }

    [Fact]
    public async Task NextNodesDuringReload()
    {
        string[] n = ["""{"id":"a","type":"jsFilter"}""", """{"id":"b","type":"jsFilter"}""", """{"id":"c","type":"jsFilter"}"""];
        var v1 = T.Chain("r", n, [("a", "b", "Success"), ("a", "c", "False")]);
        var v2 = T.Chain("r", n[..2], [("a", "b", "Success")]);
        var ctx = Ctx(v1);
        using var cts = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => { while (!cts.IsCancellationRequested) Assert.All(ctx.GetNextNodes(new("a"), "False"), x => Assert.Equal("c", x.GetNodeId().Id)); })).ToArray();
        for (var i = 0; i < 100; i++) ctx.ReloadSelf(i % 2 == 1 ? v1 : v2);
        ctx.ReloadSelf(v2);
        await cts.CancelAsync();
        await Task.WhenAll(readers);
        Assert.Empty(ctx.GetNextNodes(new("a"), "False"));
    }

    // ---- pool ----
    private static string Plain(string id) => T.Chain(id, [T.Js("s1")], []);

    [Fact]
    public async Task Pool_LoadGetDelReloadStop()
    {
        var pool = new RuleEnginePool();
        var seen = new ConcurrentDictionary<string, byte>();
        var config = T.Config(c => { c.Logger = null; c.OnDebug = (id, _, _, _, _, _) => seen[id] = 0; });
        pool.Load(Path.Combine(AppContext.BaseDirectory, "testdata", "rule", "*.json"), Options.WithConfig(config));
        foreach (var id in (string[])["chain_call_rest_api", "chain_has_sub_chain_node", "chain_msg_type_switch", "not_debug_mode_chain", "sub_chain"]) Assert.NotNull(pool.Get(id));
        Assert.Null(pool.Get("aa"));
        pool.Del("sub_chain");
        Assert.Null(pool.Get("sub_chain"));
        pool.OnMsg(Msg());
        await T.Until(() => seen.ContainsKey("chain_has_sub_chain_node") && seen.ContainsKey("chain_msg_type_switch"));
        var e = pool.Get("not_debug_mode_chain")!;
        await e.StopAsync();
        Assert.True(Errors.Is((await T.Run(e, Msg())).Err, Errors.EngineShuttingDown));
        pool.Stop();
        Assert.Empty(pool.Entries);
    }

    [Fact]
    public void Pool_AliasAndConcurrentNew()
    {
        var pool = new RuleEnginePool();
        var e = (RuleEngine)pool.New("primary", Plain("human"), Options.WithConfig(T.Config()));
        Assert.Equal("primary", e.Id);
        Assert.Equal(["human"], e.Aliases);
        Assert.Same(pool.Get("primary"), pool.Get("human"));
        Assert.Null(pool.Get("not-exist"));
        pool.Del("human");
        Assert.True(pool.Get("primary") is null && pool.Get("human") is null);
        Assert.Empty(((RuleEngine)pool.New("", Plain("plain"))).Aliases);
        pool.New("p2", Plain("a2"));
        pool.Stop();
        Assert.True(pool.Get("p2") is null && pool.Get("a2") is null);

        var created = 0;
        pool.Callbacks = new() { OnNew = (_, _) => Interlocked.Increment(ref created) };
        var all = new IRuleEngine[20];
        Parallel.For(0, 20, i => all[i] = pool.New("same", Plain("x")));
        Assert.All(all, x => Assert.Same(all[0], x));
        Assert.Same(all[0], pool.Get("same"));
        Assert.Equal(1, created);
    }

    // ---- registry ----
    private sealed class NoConfig : NodeBase { public override string Type => "test/noConfig"; public override INode New() => new NoConfig(); }
    private sealed class HasPtrConfig { public int? Num { get; set; } public string Url { get; set; } = ""; }
    private sealed class HasPtr : NodeBase { public HasPtrConfig Config { get; } = new(); public override string Type => "test/configHasPtr"; public override INode New() => new HasPtr(); }
    private sealed class Inner { public string A { get; set; } = ""; }
    private sealed class DefaultsConfig
    {
        public int Num { get; set; }
        [Field("服务器地址", "broker服务器地址", Validate = "required")] public string Url { get; set; } = "";
        public bool IsSsl { get; set; }
        public List<string>? Params { get; set; }
        public int A { get; set; }
        public long B { get; set; }
        public double C { get; set; }
        public Dictionary<string, string>? D { get; set; }
        public Inner E { get; set; } = new();
        public ushort F { get; set; }
    }
    private sealed class Defaults : NodeBase, IComponentDef
    {
        public DefaultsConfig Config { get; } = new() { Url = "http://localhost:8080", Num = 5, E = new() { A = "测试" } };
        public override string Type => "test/defaultConfig";
        public override INode New() => new Defaults();
        public ComponentForm Def() => new() { Label = "默认测试组件", Desc = "用法xxxxx", RelationTypes = ["aa", "bb"] };
    }

    [Fact]
    public void Registry_FormsAndCustom()
    {
        var reg = new RuleComponentRegistry();
        foreach (var n in (INode[])[new NoConfig(), new HasPtr(), new Defaults()]) reg.Register(n);
        var form = reg.GetComponentForms().GetComponent("test/defaultConfig")!;
        Assert.Equal(10, form.Fields!.Count);
        var url = form.Fields.Single(f => f.Name == "url");
        Assert.Equal(("string", "required", "服务器地址", "broker服务器地址"), (url.Type, url.Validate, url.Label, url.Desc));
        var e = form.Fields.Single(f => f.Name == "e");
        Assert.Equal(("struct", "测试"), (e.Type, e.Fields!.Single().DefaultValue));
        Assert.Equal("默认测试组件", form.Label);
        Assert.Equal(["aa", "bb"], form.RelationTypes!);
        var n0 = reg.GetComponents().Count;
        reg.Unregister("test/configHasPtr");
        Assert.Equal(n0 - 1, reg.GetComponents().Count);

        var (def, custom) = (new RuleComponentRegistry(), new RuleComponentRegistry());
        var both = new CustomComponentRegistry(def, custom);
        def.Register(new NoConfig());
        both.Register(new HasPtr());
        Assert.Equal("test/configHasPtr", both.NewNode("test/configHasPtr").Type);
        Assert.Equal("test/noConfig", both.NewNode("test/noConfig").Type);
        Assert.ThrowsAny<RuleGoException>(() => both.NewNode("invalid_type"));
        Assert.Equal(2, both.GetComponents().Count);
        both.Unregister("test/configHasPtr");
        Assert.ThrowsAny<RuleGoException>(() => both.NewNode("test/configHasPtr"));
        Assert.Equal("test/noConfig", both.NewNode("test/noConfig").Type);
    }

    [Fact]
    public void Registry_Alias()
    {
        var reg = new RuleComponentRegistry();
        reg.Register(new NoConfig());
        reg.RegisterAlias("test/noConfig", "a1", "a2", "tmp");
        foreach (var a in (string[])["a1", "a2"]) Assert.Equal("test/noConfig", reg.NewNode(a).Type);
        Assert.Equal("component not found: test/nonexistent", Assert.ThrowsAny<RuleGoException>(() => reg.RegisterAlias("test/nonexistent", "x")).Message);
        reg.Register(new HasPtr());
        Assert.Equal("alias conflicts with existing component: test/configHasPtr", Assert.ThrowsAny<RuleGoException>(() => reg.RegisterAlias("test/noConfig", "test/configHasPtr")).Message);
        reg.Unregister("tmp");
        Assert.ThrowsAny<RuleGoException>(() => reg.NewNode("tmp"));
        Assert.Equal("test/noConfig", reg.NewNode("test/noConfig").Type);
        Assert.Contains("a1", reg.GetComponents().Keys);
        reg.Unregister("test/noConfig");
        foreach (var a in (string[])["test/noConfig", "a1", "a2"]) Assert.ThrowsAny<RuleGoException>(() => reg.NewNode(a));
    }
}
