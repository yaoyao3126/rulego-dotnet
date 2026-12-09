using RuleGo.Endpoints;
namespace RuleGo.Tests.Types;

/// <summary>Ported from api/types: aspect, component, config, dsl, engine, logger, options, status, types, endpoint, metrics.</summary>
public class TypesMoreTests
{
    private sealed class Every(int order) : IAroundAspect, IBeforeAspect, IAfterAspect, IStartAspect, IEndAspect, ICompletedAspect,
        IOnChainBeforeInitAspect, IOnNodeBeforeInitAspect, IOnCreatedAspect, IOnReloadAspect, IOnDestroyAspect
    {
        public int Order => order;
        public IAspect New() => this;
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public ValueTask<(RuleMsg Msg, bool Proceed)> AroundAsync(IRuleContext ctx, RuleMsg msg, string relationType) => new((msg, true));
        public RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType) => msg;
        public RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType) => msg;
        public RuleMsg Start(IRuleContext ctx, RuleMsg msg) => msg;
        public RuleMsg End(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType) => msg;
        public RuleMsg Completed(IRuleContext ctx, RuleMsg msg) => msg;
        public void OnChainBeforeInit(Config config, RuleChain def) { }
        public void OnNodeBeforeInit(Config config, RuleNode def) { }
        public void OnCreated(INodeCtx chainCtx) { }
        public void OnReload(INodeCtx parentCtx, INodeCtx ctx) { }
        public void OnDestroy(INodeCtx chainCtx) { }
    }

    private sealed class OrderOnly(int order) : IAspect { public int Order => order; public IAspect New() => this; }

    [Fact]
    public void AspectList_SortsAndSelectsByKind()
    {
        var (late, early, plain) = (new Every(200), new Every(100), new OrderOnly(50));
        var list = new AspectList([late, plain, early]);
        Assert.Equal([plain, early, late], list.Items);
        void Check<TA>() where TA : class, IAspect { var a = list.Of<TA>(); Assert.Equal(2, a.Length); Assert.Same(early, a[0]); }
        Check<IAroundAspect>(); Check<IBeforeAspect>(); Check<IAfterAspect>();
        Check<IStartAspect>(); Check<IEndAspect>(); Check<ICompletedAspect>();
        Check<IOnChainBeforeInitAspect>(); Check<IOnNodeBeforeInitAspect>(); Check<IOnCreatedAspect>(); Check<IOnReloadAspect>(); Check<IOnDestroyAspect>();
    }

    private static ComponentFormList Forms() => new()
    {
        ["bNode"] = new() { Type = "bNode", Category = "filter", Order = 2 },
        ["aNode"] = new() { Type = "aNode", Category = "filter", Order = 1 },
        ["cNode"] = new() { Type = "cNode", Category = "action" },
    };

    [Fact]
    public void ComponentFormList_GetSortPage()
    {
        var list = Forms();
        Assert.Equal("filter", list.GetComponent("aNode")!.Category);
        Assert.Null(list.GetComponent("missing"));
        Assert.Null(new ComponentFormList().GetComponent("aNode"));
        Assert.Equal(["cNode", "aNode", "bNode"], list.Sorted().Select(f => f.Type));
        Assert.Equal(["mNode", "zNode"], new ComponentFormList { ["z"] = new() { Type = "zNode", Category = "f" }, ["m"] = new() { Type = "mNode", Category = "f" } }.Sorted().Select(f => f.Type));
        Assert.Empty(new ComponentFormList().Sorted());
        var (page, total) = list.GetByPage(1, 2);
        Assert.Equal((3, 2, "cNode"), (total, page.Count, page[0].Type));
        Assert.Single(list.GetByPage(2, 2).Items);
        Assert.Equal((0, 3), (list.GetByPage(4, 1).Items.Count, list.GetByPage(4, 1).Total));
        Assert.ThrowsAny<RuleGoException>(() => list.GetByPage(5, 1));
        Assert.ThrowsAny<RuleGoException>(() => list.GetByPage(0, 1));
        Assert.ThrowsAny<RuleGoException>(() => list.GetByPage(1, 0));
        Assert.Equal((0, 0), (new ComponentFormList().GetByPage(1, 10).Items.Count, new ComponentFormList().GetByPage(1, 10).Total));
        List<ComponentFormField> fields = [new() { Name = "path", Type = "string" }, new() { Name = "port", Type = "int" }];
        Assert.Equal("int", fields.Find(f => f.Name == "port")!.Type);
        var slice = new ComponentSlice();
        Assert.Empty(slice.Components());
        var n = new Components.Common.CommentNode();
        slice.Add(n, new Components.Common.CommentNode());
        Assert.Equal(2, slice.Components().Length);
        Assert.Same(n, slice.Components()[0]);
    }

    [Fact]
    public void Config_DefaultsAndUdf()
    {
        var c = RuleEngine.NewConfig();
        Assert.Equal(TimeSpan.FromSeconds(2), c.ScriptMaxExecutionTime);
        Assert.True(c.EndpointEnabled && c.OnEndWithFailure);
        Assert.NotNull(c.Logger);
        Assert.Equal(0, c.Properties.Count);
        c.RegisterUdf("upper", (Func<string, string>)(s => s));
        c.RegisterUdf("count", 42);
        c.RegisterUdf("jsHelper", new Script(ScriptTypes.Js, "function jsHelper(){}"));
        c.RegisterUdf("allHelper", new Script(ScriptTypes.All, "function allHelper(){}"));
        c.RegisterUdf("luaHelper", new Script(ScriptTypes.Lua, "function luaHelper(){}"));
        Assert.Equal(42, c.GetUdf("count"));
        Assert.Equal("function jsHelper(){}", c.GetUdf("jsHelper", ScriptTypes.Js));
        Assert.Equal("function allHelper(){}", c.GetUdf("allHelper"));
        Assert.Null(c.GetUdf("missing"));
        Assert.Null(c.GetUdf("jsHelper"));
        var all = c.GetUdfs();
        Assert.Equal(5, all.Count);
        Assert.Equal(new Script(ScriptTypes.Js, "function jsHelper(){}"), all["Js#jsHelper"]);
        Assert.Equal(["jsHelper"], c.GetUdfs(ScriptTypes.Js).Keys);
        Assert.Empty(c.GetUdfs(ScriptTypes.Python));
        Assert.Null(RuleEngine.NewConfig().GetUdf("x"));
        foreach (var mode in (string[])["off", "summary", "detail"]) Assert.Equal(mode, new Config { RunLogMode = mode }.RunLogMode);
        Assert.Equal("off", new Config { Logger = null, RunLogMode = "typo" }.RunLogMode);
    }

    [Fact]
    public async Task DefaultPool_RunsTasks()
    {
        var pool = new WorkerPool();
        var done = new TaskCompletionSource();
        pool.Submit(() => { done.SetResult(); return Task.CompletedTask; });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        pool.Release();
    }

    [Fact]
    public void Dsl_AdditionalInfo()
    {
        var chain = new RuleChain { Metadata = new() { Nodes = [new() { Id = "n1", Type = "jsFilter" }, new() { Id = "n2", Type = "log" }] } };
        Assert.Equal("log", chain.GetNode("n2")!.Type);
        Assert.Null(chain.GetNode("missing"));
        var info = new RuleChainBaseInfo { AdditionalInfo = new() { ["author"] = "admin" } };
        Assert.Equal("admin", info.GetAdditionalInfo("author"));
        info.PutAdditionalInfo("version", "1.0.0");
        Assert.Equal("1.0.0", info.GetAdditionalInfo("version"));
        Assert.Null(info.GetAdditionalInfo("missing"));
        // Go drops a value put into a nil map; .NET creates the map, so the value is kept.
        var empty = new RuleChainBaseInfo();
        Assert.Null(empty.GetAdditionalInfo("any"));
        empty.PutAdditionalInfo("k", "v");
        Assert.Equal("v", empty.GetAdditionalInfo("k"));
        Assert.Equal(100, new RuleNode { AdditionalInfo = new() { ["layoutX"] = 100 } }.GetAdditionalInfo("layoutX"));
        Assert.Null(new RuleNode().GetAdditionalInfo("any"));
    }

    [Fact]
    public void EngineOptions()
    {
        var config = RuleEngine.NewConfig(c => c.Logger = null);
        var pool = new RuleEnginePool();
        var aspect = new Every(100);
        var e = new RuleEngine("opts", T.Chain("opts", [T.Js("s1")], []), Options.WithConfig(config), Options.WithAspects(aspect), Options.WithRuleEnginePool(pool), Options.WithMaxReloadWaiters(500));
        Assert.Equal(TimeSpan.FromSeconds(2), e.Config.ScriptMaxExecutionTime);
        Assert.Contains(e.Aspects, a => ReferenceEquals(a, aspect));
        Assert.Same(pool, e.RootRuleChainCtx!.GetRuleEnginePool());
        Assert.Equal(500, e.GetReloadWaitersStats().Max);
    }

    /// <summary>Go TestConfigOptions, TestWithRunLogMode and TestWithDefaultPool. Go's With* option functions are C# init properties.</summary>
    [Fact]
    public async Task Config_Properties_RunLogModeFallback_Pool()
    {
        var (registry, parser, locker, cache, nodePool, logger) = (new RuleComponentRegistry(), new JsonParser(), new LocalLocker(), new MemoryCache(), new NodePool(), new StdLogger(TextWriter.Null));
        var c = new Config
        {
            ComponentsRegistry = registry, OnDebug = (_, _, _, _, _, _) => { }, OnEnd = (_, _, _, _) => { }, OnRuleChainCompleted = (_, _) => { }, OnEndWithFailure = false,
            Pool = new WorkerPool(4), NodePool = nodePool, MsgMaxHops = 100, ScriptMaxExecutionTime = TimeSpan.FromSeconds(5), Parser = parser, Logger = logger,
            SecretKey = "0123456789abcdef0123456789abcdef", EndpointEnabled = false, Locker = locker, Owner = "tenant-a", Cache = cache,
        };
        Assert.Equal((registry, parser, logger, nodePool), (c.ComponentsRegistry, c.Parser, c.Logger, c.NodePool));
        Assert.Equal((100L, TimeSpan.FromSeconds(5), false, false), (c.MsgMaxHops, c.ScriptMaxExecutionTime, c.OnEndWithFailure, c.EndpointEnabled));
        Assert.Equal(("0123456789abcdef0123456789abcdef", "tenant-a"), (c.SecretKey, c.Owner));
        Assert.True(c.OnDebug is not null && c.OnEnd is not null && c.OnRuleChainCompleted is not null);
        Assert.Same(locker, c.Locker);
        Assert.Same(cache, c.Cache);
        var done = new TaskCompletionSource();
        c.Pool!.Submit(() => { done.SetResult(); return Task.CompletedTask; });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        c.Pool.Release();

        foreach (var mode in (string[])[RunLogModes.Off, RunLogModes.Summary, RunLogModes.Detail, ""]) Assert.Equal(mode, new Config { RunLogMode = mode }.RunLogMode);
        using var w = new StringWriter();
        Assert.Equal(RunLogModes.Off, new Config { Logger = new StdLogger(w), RunLogMode = "typo" }.RunLogMode);
        Assert.Contains("unknown mode", w.ToString());
        Assert.Equal(RunLogModes.Off, new Config { Logger = null, RunLogMode = "typo" }.RunLogMode);
    }

    [Fact]
    public void StdLogger_LevelsAndOutput()
    {
        using var buf = new StringWriter();
        var log = new StdLogger(buf);
        Assert.Equal(LogLevel.Info, log.Level);
        log.Debug("hidden 1");
        log.Info("info 3");
        log.Warn("warn 4");
        log.Error("error 5");
        var s = buf.ToString();
        Assert.DoesNotContain("hidden", s);
        Assert.Contains("[INFO] info 3", s);
        Assert.Contains("[WARN] warn 4", s);
        Assert.Contains("[ERROR] error 5", s);
        log.Level = LogLevel.Debug;
        log.Debug("shown");
        Assert.Contains("[DEBUG] shown", buf.ToString());
        using var other = new StringWriter();
        log.SetOutput(other);
        log.Info("redirected");
        Assert.Contains("redirected", other.ToString());
        Assert.DoesNotContain("redirected", buf.ToString());
        Assert.NotNull(StdLogger.Default);
    }

    [Theory]
    [InlineData(NodeStatus.None, "none")]
    [InlineData(NodeStatus.Connected, "connected")]
    [InlineData(NodeStatus.Reconnecting, "reconnecting")]
    [InlineData(NodeStatus.Disconnected, "disconnected")]
    [InlineData((NodeStatus)99, "none")]
    public void NodeStatus_Json(NodeStatus status, string text) => Assert.Equal($"\"{text}\"", GoJson.Serialize(status));

    [Fact]
    public void Configuration_Copy_And_NodeRequests()
    {
        var src = new Configuration { ["timeout"] = 30, ["host"] = "localhost" };
        var dst = src.Copy();
        dst["extra"] = true;
        Assert.Equal((3, 2, 30), (dst.Count, src.Count, (int)dst["timeout"]!));
        var r = NodeRequest.Execute("n1");
        Assert.Equal(("n1", null, null), (r.NodeId, r.RelationTypes, r.Msg));
        var msg = T.Msg("T", "{}");
        Assert.Same(msg, NodeRequest.Execute("n1", msg).Msg);
        Assert.Equal([], NodeRequest.ExecuteNext("n1").RelationTypes!);
        Assert.Equal(["Success", "Failure"], NodeRequest.ExecuteNext("n1", "Success", "Failure").RelationTypes!);
        var withMsg = NodeRequest.ExecuteNext("n1", msg, "Success");
        Assert.Equal(["Success"], withMsg.RelationTypes!);
        Assert.Same(msg, withMsg.Msg);
    }

    [Fact]
    public void RuleContextOptions()
    {
        var rc = new DefaultRuleContext(Context.Background, T.Config(), null, null, null, null, null, null);
        OnEndFunc end = (_, _, _, _) => { };
        Options.OnEnd(end)(rc);
        Assert.Same(end, rc.EndFunc);
        var ctx = Context.Background.WithValue("k", "v");
        Options.WithContext(ctx)(rc);
        Assert.Same(ctx, rc.Context);
        Action done = () => { };
        Options.OnAllNodeCompleted(done)(rc);
        Options.DebugMode(true)(rc);
        Assert.True(rc.IsDebugMode);
        Options.DebugMode(false)(rc);
        Assert.False(rc.IsDebugMode);
        Options.StartNode()(rc);
        Assert.Null(rc.RestoreNodes);
        Options.StartNode("a", "b")(rc);
        Assert.Equal(2, rc.RestoreNodes!.Length);
        Assert.Null(rc.RestoreNodes[0].RelationTypes);
        Options.TellNext("")(rc);
        Assert.Equal(2, rc.RestoreNodes.Length);
        Options.TellNext("n1", "Success")(rc);
        Assert.Equal(("n1", "Success"), (rc.RestoreNodes!.Single().NodeId, rc.RestoreNodes.Single().RelationTypes!.Single()));
        Options.RestoreNodes(NodeRequest.Execute("x"), NodeRequest.ExecuteNext("y"))(rc);
        Assert.Equal(2, rc.RestoreNodes!.Length);
    }

    [Fact]
    public void Router_And_DynamicEndpoint_Options()
    {
        var config = T.Config();
        var pool = new RuleEnginePool();
        var router = new Router { Config = config, RuleEnginePool = pool, RuleEnginePoolFunc = _ => pool, ContextFunc = (c, _) => c, Definition = new() { Id = "r1" } };
        Assert.Equal((config, "r1"), (router.Config, router.Definition!.Id));
        Assert.Same(pool, router.GetPool(new Exchange(new MessageBase(), new MessageBase())));
        var ep = new DynamicEndpoint();
        var chain = new RuleChain();
        Action<IDynamicEndpoint>[] opts =
        [
            e => e.SetId("ep-1"), e => e.Config = config, e => e.RouterOptions = r => r.RuleEnginePool = pool, e => e.Restart = true,
            e => e.ChainCtx = null, e => e.DeferredRouters = true, e => e.SetInterceptors((_, _) => true), e => e.RuleChain = chain,
        ];
        foreach (var o in opts) o(ep);
        Assert.Equal(("ep-1", true, true), (ep.Id, ep.Restart, ep.DeferredRouters));
        Assert.Same(config, ep.Config);
        Assert.Same(chain, ep.RuleChain);
        Assert.NotNull(ep.RouterOptions);
    }

    private sealed class Recording : ISender { public readonly List<byte[]> Frames = []; public void Send(byte[] data) => Frames.Add(data); }

    [Fact]
    public void Session_KeyAndLastSeen()
    {
        var sender = new Recording();
        var s = new Session("192.168.1.1:9000", sender);
        Assert.Equal(("192.168.1.1:9000", false), (s.Key, s.IsResolved));
        Assert.Same(sender, s.Sender);
        Assert.True(s.LastSeen > DateTime.UtcNow.AddMinutes(-1));
        s.SetKey("");
        Assert.Equal(("192.168.1.1:9000", false), (s.Key, s.IsResolved));
        s.SetKey("device-001");
        Assert.Equal(("device-001", true), (s.Key, s.IsResolved));
        var past = DateTime.UtcNow.AddHours(-1);
        s.TouchAt(past);
        Assert.Equal(past, s.LastSeen);
        s.Touch();
        Assert.True(s.LastSeen > past);
    }

    [Fact]
    public async Task EngineMetrics_SnapshotsAndConcurrency()
    {
        var m = new EngineMetrics();
        m.IncrementCurrent(); m.IncrementCurrent(); m.DecrementCurrent(); m.IncrementTotal(); m.IncrementFailed(); m.IncrementSuccess();
        var got = m.Get();
        Assert.Equal((1L, 1L, 1L, 1L), (got.Current, got.Total, got.Failed, got.Success));
        got.IncrementCurrent();
        Assert.Equal(1, m.Get().Current);
        m.Reset();
        Assert.Equal((0L, 0L), (m.Total, m.Current));
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => { m.IncrementCurrent(); m.IncrementTotal(); m.IncrementSuccess(); m.DecrementCurrent(); })));
        Assert.Equal((0L, 50L, 50L), (m.Current, m.Total, m.Success));
    }
}
