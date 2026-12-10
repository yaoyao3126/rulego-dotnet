using RuleGo.Components.Action;
using RuleGo.Endpoints;
namespace RuleGo.Tests.Engine;

/// <summary>Ported from components/base, node_pool and the test/integration connection sharing tests.</summary>
public class SharedResourceTests
{
    private sealed class Conn(string addr) { public string Addr => addr; public bool Closed; }

    private sealed class ConnConfig { [Field("Server", "", Ref = "primary")] public string Server { get; set; } = ""; }
    private sealed class ConnNode : NodeBase, ISharedNode, IConnectionStatus, IBorrower
    {
        public readonly SharedNode<Conn> Shared = new();
        public static int Created;
        public ConnConfig Config { get; } = new();
        public override string Type => "test/conn";
        public override INode New() => new ConnNode();
        public object? GetInstance() => Shared.Get();
        public bool IsBorrower => Shared.IsBorrower;
        public string RefTarget => Config.Server;
        public StatusInfo ConnectionStatus() => Shared.ConnectionStatus();
        public override void Init(Config ruleConfig, Configuration configuration)
        {
            Maps.Decode(configuration, Config);
            Shared.Init(ruleConfig, Type, Config.Server, ruleConfig.NodeClientInitNow, () =>
            {
                if (Config.Server == "down") throw new RuleGoException("unreachable");
                Interlocked.Increment(ref Created);
                return new Conn(Config.Server);
            }, c => c.Closed = true);
            Shared.BindChain(configuration);
        }
        protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
        {
            try { msg.Metadata.PutValue("addr", Shared.Get().Addr); ctx.TellSuccess(msg); } catch (RuleGoException e) { ctx.TellFailure(msg, e); }
        }
        public override void Destroy() => Shared.Close();
    }

    /// <summary>Go's endpoint/testConn: an endpoint holding a shared connection that can borrow through ref://.</summary>
    private sealed class ConnEndpoint : EndpointBase, ISharedNode, IBorrower
    {
        public readonly SharedNode<Conn> Shared = new();
        public ConnConfig Config { get; } = new();
        public override string Type => "endpoint/testConn";
        public override string Id => Config.Server;
        public override INode New() => new ConnEndpoint();
        public override void Init(Config ruleConfig, Configuration configuration)
        {
            Logger = null;
            Maps.Decode(configuration, Config);
            Shared.Init(ruleConfig, Type, Config.Server, false, () => new Conn(Config.Server), c => c.Closed = true);
            Shared.BindChain(configuration);
        }
        public override Task StartAsync() => Task.CompletedTask;
        public override string AddRouter(Router router, params object?[] args) { EnsureRouterId(router); RouterStorage[router.Id] = router; return router.Id; }
        public override void RemoveRouter(string routerId, params object?[] args) => RouterStorage.TryRemove(routerId, out _);
        public object? GetInstance() => Shared.Get();
        public bool IsBorrower => Shared.IsBorrower;
        public string RefTarget => Config.Server;
        public override void Destroy() => Shared.Close();
    }

    static SharedResourceTests()
    {
        try { EndpointRegistry.Default.Register(new ConnEndpoint()); } catch (RuleGoException) { }
    }

    private static string EpChain(string id, string[] endpoints, params string[] nodes) =>
        $$$"""{"ruleChain":{"id":"{{{id}}}","root":true},"metadata":{"endpoints":[{{{string.Join(",", endpoints)}}}],"nodes":[{{{string.Join(",", nodes)}}}],"connections":[]}}""";
    private static string ConnEp(string id, string server) => $$$"""{"id":"{{{id}}}","type":"endpoint/testConn","configuration":{"server":"{{{server}}}"}}""";
    private static ConnEndpoint Ep(IRuleEngine e, string id) => Assert.IsType<ConnEndpoint>(e.RootRuleChainCtx!.Resources.TryLookup(id, out var r) ? r : null);

    /// <summary>Go chain_endpoint_borrow_test.go: endpoint → lazy chain node, endpoint → endpoint, borrow cycles, chain ctx injection.</summary>
    [Fact]
    public async Task Chain_EndpointBorrows_NodeEndpointCycleAndInjection()
    {
        var js = T.Js("n1");
        var e = new RuleEngine(T.Id(), EpChain("lazy", [ConnEp("ep_borrower", "ref://src")], Node("src", "deviceA"), js), Options.WithConfig(Cfg()));
        var borrowed = Ep(e, "ep_borrower").Shared.Get();
        Assert.Same(Get(e, "src").Shared.Get(), borrowed); // the lazy node connected on the endpoint's behalf
        Assert.Equal("deviceA", borrowed.Addr);
        await e.StopAsync();

        e = new RuleEngine(T.Id(), EpChain("epep", [ConnEp("ep_src", "brokerA"), ConnEp("ep_borrower", "ref://ep_src")], js), Options.WithConfig(Cfg()));
        Assert.Same(Ep(e, "ep_src").Shared.Get(), Ep(e, "ep_borrower").Shared.Get());
        Assert.Equal("brokerA", Ep(e, "ep_borrower").Shared.Get().Addr);
        await e.StopAsync();

        // A ref:// cycle must not recurse forever: deploying either fails or the borrowers report the cycle.
        var deploy = Task.Run(async () =>
        {
            try
            {
                var c = new RuleEngine(T.Id(), EpChain("cyc", [ConnEp("ep_borrower", "ref://a")], Node("a", "ref://b"), Node("b", "ref://a")), Options.WithConfig(Cfg()));
                Assert.ThrowsAny<RuleGoException>(() => Ep(c, "ep_borrower").Shared.Get());
                await c.StopAsync();
            }
            catch (RuleGoException) { }
        }, TestContext.Current.CancellationToken);
        await deploy.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        e = new RuleEngine(T.Id(), EpChain("inj", [ConnEp("ep1", "standalone")], js), Options.WithConfig(Cfg()));
        Assert.Equal("standalone", Ep(e, "ep1").Shared.Get().Addr);
        await e.StopAsync();
    }

    private static Config Cfg(Action<Config>? f = null) => T.Config(c =>
    {
        c.Logger = null;
        var r = new RuleComponentRegistry();
        foreach (var n in RuleComponentRegistry.Default.GetComponents().Values) r.Register(n);
        r.Register(new ConnNode());
        c.ComponentsRegistry = r;
        f?.Invoke(c);
    });

    private static string Node(string id, string server) => $$$"""{"id":"{{{id}}}","type":"test/conn","configuration":{"server":"{{{server}}}"}}""";
    private static ConnNode Get(IRuleEngine e, string id) => Assert.IsType<ConnNode>(((RuleNodeCtx)e.RootRuleChainCtx!.GetNodeById(new(id))!).Node);
    private static RuleEngine Chain(Config c, params string[] nodes) => new(T.Id(), T.Chain("c", nodes, []), Options.WithConfig(c));

    // ---- SharedNode ----
    private static SharedNode<Conn> Shared(Func<Conn> create, bool now = false, bool soft = false)
    {
        var s = new SharedNode<Conn>();
        s.Init(T.Config(c => c.Logger = null), "t", "srv", now, create, c => c.Closed = true, soft);
        return s;
    }

    [Fact]
    public async Task SharedNode_LazyOnce_FailFast_Refresh_Close()
    {
        var calls = 0;
        var s = Shared(() => { Interlocked.Increment(ref calls); Thread.Sleep(20); return new("a"); });
        Assert.False(s.Initialized);
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => s.Get())));
        Assert.True(all.All(c => ReferenceEquals(c, all[0])) && calls == 1 && s.Initialized);
        Assert.Equal(NodeStatus.Connected, s.ConnectionStatus().Status);
        var fresh = new Conn("b");
        s.Refresh(fresh);
        Assert.Same(fresh, s.Get());
        s.Close();
        Assert.True(fresh.Closed && !s.Initialized);
        Assert.Equal("a", s.Get().Addr);

        var fails = 0;
        var f = Shared(() => { Interlocked.Increment(ref fails); throw new RuleGoException("down"); });
        f.InitFailRetryInterval = TimeSpan.FromMilliseconds(200);
        for (var i = 0; i < 5; i++) Assert.ThrowsAny<RuleGoException>(() => f.Get());
        Assert.Equal(1, fails); // inside the retry window the cached failure answers
        Assert.Equal((NodeStatus.Reconnecting, "down"), (f.ConnectionStatus().Status, f.ConnectionStatus().Message));
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.ThrowsAny<RuleGoException>(() => f.Get());
        Assert.Equal(2, fails);
        f.Close(); // clears the failure
        Assert.ThrowsAny<RuleGoException>(() => f.Get());
        Assert.Equal(3, fails);
        f.Refresh(fresh);
        Assert.Same(fresh, f.Get());

        Assert.ThrowsAny<RuleGoException>(() => Shared(() => throw new RuleGoException("x"), now: true));
        var soft = Shared(() => throw new RuleGoException("x"), now: true, soft: true);
        Assert.Equal(NodeStatus.Reconnecting, soft.ConnectionStatus().Status);
        Assert.ThrowsAny<RuleGoException>(() => new SharedNode<Conn>().Get());
    }

    // ---- same chain ----
    [Fact]
    public void Chain_BorrowRefreshCloseReload()
    {
        var e = Chain(Cfg(), Node("src", "A"), Node("borrower", "ref://src"), Node("other", "B"));
        var (src, borrower, other) = (Get(e, "src"), Get(e, "borrower"), Get(e, "other"));
        Assert.Same(src.Shared.Get(), borrower.Shared.Get());
        Assert.NotSame(src.Shared.Get(), other.Shared.Get());
        Assert.True(e.RootRuleChainCtx!.Resources.TryLookup("src", out _));
        Assert.Equal(NodeStatus.Connected, borrower.ConnectionStatus().Status);
        var fresh = new Conn("A2");
        src.Shared.Refresh(fresh);
        Assert.Same(fresh, borrower.Shared.Get());
        borrower.Destroy();
        Assert.False(fresh.Closed); // only the owner closes
        src.Destroy();
        Assert.True(fresh.Closed);
        Assert.False(e.RootRuleChainCtx.Resources.TryLookup("src", out _));

        // Lazy owner is connected on behalf of the borrower.
        e = Chain(Cfg(), Node("src", "A"), Node("borrower", "ref://src"));
        Assert.Equal("A", Get(e, "borrower").Shared.Get().Addr);
        // Registration survives a redeploy.
        var dsl = T.Chain("c", [Node("src", "A"), Node("borrower", "ref://src")], []);
        var eager = new RuleEngine(T.Id(), dsl, Options.WithConfig(Cfg(c => c.NodeClientInitNow = true)));
        eager.ReloadSelf(dsl);
        Assert.True(eager.RootRuleChainCtx!.Resources.TryLookup("src", out _));
        Assert.Same(Get(eager, "src").Shared.Get(), Get(eager, "borrower").Shared.Get());
        // Statuses aggregate per node.
        Assert.Equal(NodeStatus.Connected, ((IChainStatuses)eager.RootRuleChainCtx).Statuses()["src"].Status);
    }

    [Fact]
    public void Chain_LazyOwnerInitFailureIsReportedToBorrower()
    {
        var e = Chain(Cfg(), Node("src", "down"), Node("b", "ref://src"));
        var err = Assert.ThrowsAny<RuleGoException>(() => Get(e, "b").Shared.Get());
        Assert.Contains("chain node src init", err.Message);
        Assert.Contains("unreachable", err.Message);
    }

    [Fact]
    public void Chain_CyclesAndMissingRefsFail()
    {
        var e = Chain(Cfg(), Node("a", "ref://b"), Node("b", "ref://a"), Node("c", "ref://nope"), Node("d", "ref://d"));
        foreach (var id in (string[])["a", "b", "c", "d"]) Assert.ThrowsAny<RuleGoException>(() => Get(e, id).Shared.Get());
    }

    // ---- node pool ----
    private static (NodePool Pool, Config Config) Pool()
    {
        var c = Cfg();
        var p = new NodePool(c);
        c.NodePool = p;
        p.Config = c;
        return (p, c);
    }

    private static RuleNode Def(string id, string server = "S") => new() { Id = id, Type = "test/conn", Configuration = new() { ["server"] = server } };

    [Fact]
    public void PoolEntries_ExposeTheirOwnersConfig()
    {
        var (pool, config) = Pool();
        pool.Load("""{"ruleChain":{"id":"p"},"metadata":{"endpoints":[{"id":"ep","type":"endpoint/net","configuration":{"server":"127.0.0.1:0"}}],"nodes":[{"id":"n1","type":"test/conn","configuration":{"server":"S"}}]}}""");
        Assert.Same(config, pool.Get("n1")!.Config);
        Assert.NotNull(pool.Get("ep")!.Config);
    }

    [Fact]
    public async Task Pool_LoadGetDelAndEngineUse()
    {
        var (pool, config) = Pool();
        pool.Load("""{"ruleChain":{"id":"p"},"metadata":{"endpoints":[{"id":"ep","type":"endpoint/net","configuration":{"server":"127.0.0.1:0"}}],"nodes":[{"id":"n1","type":"test/conn","configuration":{"server":"S"}}]}}""");
        Assert.Equal(2, pool.GetAll().Count);
        Assert.IsType<Conn>(pool.GetInstance("n1"));
        Assert.IsType<RuleGo.Endpoints.Net.NetEndpoint>(pool.GetInstance("ep"));
        Assert.ThrowsAny<RuleGoException>(() => pool.GetInstance("nope"));
        Assert.Equal("n1", Assert.Single(pool.RuleNodeDefs).Id); // endpoints are not rule nodes
        Assert.ThrowsAny<RuleGoException>(() => pool.NewFromRuleNode(new() { Id = "js", Type = "jsFilter" }));
        var e1 = Chain(config, Node("x", "ref://n1"));
        var e2 = Chain(config, Node("x", "ref://n1"));
        Assert.Equal("S", (await T.Run(e1, T.Msg("M", "{}"))).Msg.Metadata.GetValue("addr"));
        Assert.Same(Get(e1, "x").Shared.Get(), Get(e2, "x").Shared.Get());
        // Stopping one borrower leaves the resource and the other borrower alone.
        await e1.StopAsync();
        var conn = (Conn)pool.GetInstance("n1")!;
        Assert.False(conn.Closed);
        Assert.Equal("Success", (await T.Run(e2, T.Msg("M", "{}"))).Relation);
        // Restarting the shared node reconnects borrowers.
        pool.Get("n1")!.ReloadSelf("""{"id":"n1","type":"test/conn","configuration":{"server":"S2"}}""");
        Assert.True(conn.Closed);
        Assert.Equal("S2", (await T.Run(e2, T.Msg("M", "{}"))).Msg.Metadata.GetValue("addr"));
        pool.Del("n1");
        pool.Del("n1");
        Assert.Equal("Failure", (await T.Run(e2, T.Msg("M", "{}"))).Relation);
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => { try { return pool.NewFromRuleNode(Def("race")).GetInstance(); } catch (RuleGoException) { return null; } })));
        Assert.Single(results.OfType<Conn>().Distinct());
        pool.Stop();
        Assert.Empty(pool.GetAll());
    }

    [Fact]
    public async Task Pool_Aliases()
    {
        var (pool, _) = Pool();
        pool.NewFromRuleNode(Def("a"));
        pool.AddAlias("a", "alias_a", "alias_b");
        pool.AddAlias("alias_a", "alias_c");
        Assert.Same(pool.Get("a"), pool.Get("alias_c"));
        Assert.Same(pool.GetInstance("a"), pool.GetInstance("alias_b"));
        Assert.True(pool.TryLookup("alias_a", out _));
        Assert.Single(pool.GetAll());
        Assert.Single(pool.Entries);
        pool.AddAlias("a", "a");
        pool.AddAlias("alias_a", "alias_a");
        pool.NewFromRuleNode(Def("b"));
        Assert.ThrowsAny<RuleGoException>(() => pool.AddAlias("b", "a"));
        Assert.ThrowsAny<RuleGoException>(() => pool.AddAlias("b", "alias_a"));
        Assert.ThrowsAny<RuleGoException>(() => pool.AddAlias("b", ""));
        Assert.ThrowsAny<RuleGoException>(() => pool.AddAlias("missing", "x"));
        Assert.ThrowsAny<RuleGoException>(() => pool.NewFromRuleNode(Def("alias_a"))); // must not shadow an alias
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => { for (var i = 0; i < 100; i++) Assert.Same(pool.Get("a"), pool.Get("alias_b")); })));
        var conn = (Conn)pool.GetInstance("a")!;
        pool.Del("alias_b");
        Assert.True(conn.Closed);
        foreach (var k in (string[])["a", "alias_a", "alias_b", "alias_c"]) Assert.Null(pool.Get(k));
        pool.AddAlias("b", "alias_a");
        Assert.NotNull(pool.Get("alias_a"));
        pool.Stop();
        Assert.Null(pool.Get("alias_a"));
    }

    /// <summary>Go TestAddNodeWithAlias, ...ConflictKeepsNode, ...Empty, TestAliasShadowGuard, TestRuleNodeAlias.</summary>
    [Fact]
    public void Pool_AddNodeWithAlias_ConflictEmptyAndShadowGuard()
    {
        var (pool, config) = Pool();
        RuleGo.Endpoints.Net.NetEndpoint Ep(int port) => (RuleGo.Endpoints.Net.NetEndpoint)RuleGo.Endpoints.EndpointRegistry.Default.New("endpoint/net", config, new() { ["server"] = $"127.0.0.1:{port}" });
        var a = Ep(1);
        var ctx = pool.AddNodeWithAlias("srv", a);
        Assert.Same(ctx, pool.Get("srv"));
        Assert.Same(a, pool.GetInstance("127.0.0.1:1"));
        Assert.Same(a, pool.GetInstance("srv"));
        Assert.Single(pool.GetAll()); // aliases are not listed
        Assert.Single(Assert.Single(pool.GetAllDef()).Value); // one definition, not one per alias

        // Alias conflict: the node still enters the pool, the alias keeps its old binding.
        var b = Ep(2);
        Assert.ThrowsAny<RuleGoException>(() => pool.AddNodeWithAlias("srv", b));
        Assert.Same(b, pool.GetInstance("127.0.0.1:2"));
        Assert.Same(a, pool.GetInstance("srv"));
        pool.AddAlias("127.0.0.1:2", "dup");
        Assert.Same(b, pool.GetInstance("dup"));

        // An empty alias is rejected before the node enters the pool.
        Assert.ThrowsAny<RuleGoException>(() => pool.AddNodeWithAlias("", Ep(3)));
        Assert.Null(pool.Get("127.0.0.1:3"));

        // A new node may not take an alias as its id, whichever way it is added.
        pool.AddAlias("127.0.0.1:1", "taken");
        Assert.ThrowsAny<RuleGoException>(() => pool.NewFromRuleNode(Def("taken")));
        Assert.ThrowsAny<RuleGoException>(() => pool.NewFromEndpoint(new EndpointDsl { Id = "taken", Type = "endpoint/net", Configuration = new() { ["server"] = "127.0.0.1:4" } }));
        var shadow = (RuleGo.Endpoints.Net.NetEndpoint)RuleGo.Endpoints.EndpointRegistry.Default.New("endpoint/net", config, new() { ["server"] = "taken" });
        Assert.ThrowsAny<RuleGoException>(() => pool.AddNode(shadow));
        Assert.Same(a, pool.GetInstance("taken"));

        // Rule nodes created from a definition take aliases too.
        pool.NewFromRuleNode(Def("shared_db"));
        pool.AddAlias("shared_db", "db");
        Assert.IsType<Conn>(pool.GetInstance("db"));
        pool.Stop();
        Assert.Empty(pool.GetAll());
        Assert.Null(pool.Get("srv"));
    }

    [Fact]
    public void Pool_RefCyclesRejected()
    {
        var (pool, _) = Pool();
        pool.NewFromRuleNode(Def("a", "ref://b"));
        Assert.Contains("circular ref://", Assert.ThrowsAny<RuleGoException>(() => pool.NewFromRuleNode(Def("b", "ref://a"))).Message);
        Assert.True(pool.Get("a") is not null && pool.Get("b") is null);
        Assert.Contains("circular ref://", Assert.ThrowsAny<RuleGoException>(() => pool.NewFromRuleNode(Def("self", "ref://self"))).Message);
        pool.NewFromRuleNode(Def("c"));
        pool.NewFromRuleNode(Def("d", "ref://c"));
        Assert.Same(pool.GetInstance("c"), pool.GetInstance("d"));
    }

    // ---- addressing ----
    private sealed class Target : ITargetSender
    {
        public (string, string) Last;
        public (int, int) SendToTarget(string t, byte[] d) { Last = (t, Encoding.UTF8.GetString(d)); return (1, 0); }
    }

    [Fact]
    public void TargetResolver_And_Addressing()
    {
        var ctx = new Golden.MockRuleContext(T.Config(), null);
        string R(string cfg) => new TargetResolver(cfg).Resolve(ctx, T.Msg("M", """{"id":"d1","a":{"b":"n"}}""", T.Md(("k", "m1"))));
        Assert.Equal(["", "lit", "*", "d1", "m1", "n", ""], new[] { "", "lit", "*", "${msg.id}", "${metadata.k}", "${msg.a.b}", "${metadata.none}" }.Select(R));
        Assert.True(new TargetResolver("").IsEmpty);
        var (pool, _) = Pool();
        Assert.True(Errors.Is(Record.Exception(() => Addressing.SendToRefTarget(ctx, pool, "nope", "", [])), Addressing.ResourceNotFound));
        pool.NewFromRuleNode(Def("plain"));
        Assert.True(Errors.Is(Record.Exception(() => Addressing.SendToRefTarget(ctx, pool, "plain", "", [])), Addressing.NotTargetSender));
    }

    [Fact]
    public void ConfigKeyAndNodeUtils()
    {
        Assert.Equal(ConfigKey.Of(new Dict { ["a"] = 1, ["b"] = 2 }), ConfigKey.Of(new Dict { ["b"] = 2, ["a"] = 1 }));
        Assert.NotEqual(ConfigKey.Of(new Dict { ["a"] = 1 }), ConfigKey.Of(new Dict { ["a"] = 2 }));
        Assert.Equal("n", ConfigKey.NodeIdOf(new() { [Keys.SelfDefinition] = new RuleNode { Id = "n" } }));
        Assert.Equal("", ConfigKey.NodeIdOf([]));
        Assert.Equal("", ConfigKey.NodeIdOf(new() { [Keys.SelfDefinition] = "not a node" }));
        var key = ConfigKey.Of(new Dict { ["host"] = "127.0.0.1", ["port"] = 9090 });
        Assert.Equal(16, key.Length);
        Assert.Equal(key, ConfigKey.Of(new Dict { ["port"] = 9090, ["host"] = "127.0.0.1" }));
        Assert.NotEqual(key, ConfigKey.Of(new Dict { ["host"] = "127.0.0.2", ["port"] = 9090 }));
        Assert.True(ConfigKey.Of(null).Length > 0 && ConfigKey.Of(42).Length > 0);
        Assert.Equal(("id", ""), (NodeUtils.GetInstanceId("ref://id"), NodeUtils.GetInstanceId("tcp://x")));
        var c = new Configuration { ["a"] = " x ", ["b"] = 1 };
        NodeUtils.TrimStrings(c);
        Assert.Equal("x", c["a"]);
        Assert.IsType<Dict>(NodeUtils.GetDataByType(T.Msg("M", "{}")));
        Assert.IsType<string>(NodeUtils.GetDataByType(T.Msg("M", "{}", dataType: DataTypes.Text)));
        Assert.IsType<byte[]>(NodeUtils.GetDataByType(T.Msg("M", "{}", dataType: DataTypes.Binary)));
    }

    // ---- msg_hops_budget_test.go, deploy_rollback_test.go ----
    [Fact]
    public async Task HopBudget()
    {
        var runs = 0;
        FunctionsNode.Functions.Register("hop", (c, m) => { Interlocked.Increment(ref runs); c.TellSuccess(m); });
        const string Fn = """{"id":"fn","type":"functions","configuration":{"functionName":"hop"}}""";
        string While(string cond) => T.Chain("w", [$$$"""{"id":"w","type":"while","configuration":{"condition":"{{{cond}}}","do":"fn"}}""", Fn], []);
        // A loop that never ends by itself is cut by the budget.
        var e = new RuleEngine(T.Id(), While("msg.count==nil || msg.count < 3"), Options.WithConfig(T.Config(c => { c.Logger = null; c.MsgMaxHops = 30; })));
        var (_, err, rel) = await T.Run(e, T.Msg("M", "{}"));
        Assert.True(rel == "Failure" && Errors.Is(err, Errors.MsgHopBudgetExceeded), $"{rel} {err}");
        Assert.InRange(runs, 1, 30);
        // Fan-out counts every branch.
        e = new RuleEngine(T.Id(), T.Chain("f", [T.Js("a"), T.Js("b"), T.Js("c"), T.Js("d")], T.Success(("a", "b"), ("a", "c"), ("b", "d"), ("c", "d"))), Options.WithConfig(T.Config(c => { c.Logger = null; c.MsgMaxHops = 4; })));
        var failures = 0;
        await e.OnMsgAndWaitAsync(T.Msg("M", "{}"), Options.OnEnd((_, _, x, _) => { if (Errors.Is(x, Errors.MsgHopBudgetExceeded)) Interlocked.Increment(ref failures); }));
        Assert.Equal(1, failures); // 5 hops: a b c d d
        e = new RuleEngine(T.Id(), While("msg.count==nil && metadata._loopIndex==nil"), Options.WithConfig(T.Config(c => c.Logger = null)));
        Assert.Equal("Success", (await T.Run(e, T.Msg("M", "{}"))).Relation);
    }

    /// <summary>msg_hops_budget_test.go: no budget, sub-chain recursion and a one-worker pool.</summary>
    [Fact]
    public async Task HopBudget_NoBudget_Recursion_BoundedPool()
    {
        string While(string id, string fn, string cond) => T.Chain(id,
            [$$$"""{"id":"n1","type":"while","configuration":{"condition":"{{{cond}}}","do":"n2","mode":2}}""", $$$"""{"id":"n2","type":"functions","configuration":{"functionName":"{{{fn}}}"}}"""], []);
        // Without a budget a tautology loop only ends via the break marker (after 200 rounds).
        var rounds = 0;
        FunctionsNode.Functions.Register("hopsBreak", (c, m) =>
        {
            if (Interlocked.Increment(ref rounds) >= 200) m.Metadata.PutValue(Components.Common.BreakNode.MdKeyBreak, Components.Common.BreakNode.MdValueBreak);
            c.TellSuccess(m);
        });
        var e = new RuleEngine(T.Id(), While("nb", "hopsBreak", "msg.count==nil || msg.count < 3"), Options.WithConfig(T.Config(c => { c.Logger = null; c.MsgMaxHops = 0; })));
        var r = await T.Run(e, T.Msg("TEST", """{"count":0}"""));
        Assert.Null(r.Err);
        Assert.True(rounds >= 200);

        // A node that re-enters its own chain is stopped by the budget. (Go's test node never completes its own
        // context, which leaves every run open; completing it here also proves the budget kill leaks nothing.)
        var recurse = 0;
        FunctionsNode.Functions.Register("hopsRecurse", (c, m) => { Interlocked.Increment(ref recurse); _ = c.TellFlow("hopsRecurseChain", m); c.TellSuccess(m); });
        T.New("hopsRecurseChain", T.Chain("hopsRecurseChain", ["""{"id":"r1","type":"functions","configuration":{"functionName":"hopsRecurse"}}"""], []), T.Config(c => { c.Logger = null; c.MsgMaxHops = 20; }));
        RuleEnginePool.Default.Get("hopsRecurseChain")!.OnMsg(T.Msg("TEST", "{}"));
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var first = recurse;
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(first, recurse);
        Assert.InRange(first, 1, 199);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        T.Del("hopsRecurseChain");
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Del after a budget kill took {sw.ElapsedMilliseconds}ms");

        // A one-worker pool falls back to running inline instead of deadlocking.
        FunctionsNode.Functions.Register("hopsCount", (c, m) => { m.Metadata["count"] = (int.Parse(m.Metadata["count"]) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture); c.TellSuccess(m); });
        e = new RuleEngine(T.Id(), While("bp", "hopsCount", "int(metadata.count) < 50"), Options.WithConfig(T.Config(c => { c.Logger = null; c.MsgMaxHops = 0; c.Pool = new WorkerPool(1); })));
        r = await T.Run(e, T.Msg("TEST", "{}", T.Md(("count", "0"))));
        Assert.Null(r.Err);
        Assert.Equal("50", r.Msg.Metadata["count"]);
    }

    private sealed class ProbeEndpoint : EndpointBase
    {
        public static int Live;
        public override string Type => "endpoint/probe";
        public override string Id => "probe";
        public override INode New() => new ProbeEndpoint();
        public override void Init(Config ruleConfig, Configuration configuration) => Interlocked.Increment(ref Live);
        public override Task StartAsync() => Task.CompletedTask;
        public override string AddRouter(Router router, params object?[] args) => EnsureRouterId(router);
        public override void RemoveRouter(string routerId, params object?[] args) { }
        public override void Destroy() { Interlocked.Decrement(ref Live); base.Destroy(); }
    }

    [Fact]
    public void FailedDeployDestroysCreatedEndpoints()
    {
        EndpointRegistry.Default.Register(new ProbeEndpoint());
        try
        {
            Assert.ThrowsAny<RuleGoException>(() => new RuleEngine(T.Id(), """{"ruleChain":{"id":"d","root":true},"metadata":{"endpoints":[{"id":"e1","type":"endpoint/probe"},{"id":"e2","type":"endpoint/no-such"}],"nodes":[{"id":"n","type":"comment"}]}}""", Options.WithConfig(T.Config(c => c.Logger = null))));
            Assert.Equal(0, ProbeEndpoint.Live);
        }
        finally { EndpointRegistry.Default.Unregister("endpoint/probe"); }
    }
}
