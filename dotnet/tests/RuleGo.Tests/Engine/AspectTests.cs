namespace RuleGo.Tests.Engine;

/// <summary>Port of the aspect tests in engine/engine_test.go.</summary>
public class AspectTests
{
    private sealed class EngineAspect(Action<INodeCtx>? created = null, Action<INodeCtx, INodeCtx>? reload = null, Action<INodeCtx>? destroy = null, Action? completed = null)
        : IOnChainBeforeInitAspect, IOnNodeBeforeInitAspect, IOnCreatedAspect, IOnReloadAspect, IOnDestroyAspect, ICompletedAspect
    {
        public int Order => 1;
        public IAspect New() => new EngineAspect(created, reload, destroy, completed);
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public void OnChainBeforeInit(Config config, RuleChain def) { }
        public void OnNodeBeforeInit(Config config, RuleNode def) { }
        public void OnCreated(INodeCtx c) => created?.Invoke(c);
        public void OnReload(INodeCtx p, INodeCtx c) => reload?.Invoke(p, c);
        public void OnDestroy(INodeCtx c) => destroy?.Invoke(c);
        public RuleMsg Completed(IRuleContext ctx, RuleMsg msg) { completed?.Invoke(); return msg; }
    }
    private sealed class ChainAspect : IStartAspect, IEndAspect
    {
        public int Order => 2;
        public IAspect New() => new ChainAspect();
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public RuleMsg Start(IRuleContext ctx, RuleMsg msg) { msg.Metadata["key1"] = "addValueOnStart"; return msg; }
        public RuleMsg End(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType) { msg.Metadata["key2"] = "addValueOnEnd"; return msg; }
    }
    private sealed class NodeAspect1 : IBeforeAspect, IAfterAspect
    {
        public int Order => 3;
        public IAspect New() => new NodeAspect1();
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType) => msg;
        public RuleMsg After(IRuleContext ctx, RuleMsg msg, Exception? err, string relationType) => msg;
    }
    private sealed class NodeAspect2 : IBeforeAspect, IAroundAspect
    {
        public int Order => 4;
        public IAspect New() => new NodeAspect2();
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public RuleMsg Before(IRuleContext ctx, RuleMsg msg, string relationType) => msg;
        public ValueTask<(RuleMsg, bool)> AroundAsync(IRuleContext ctx, RuleMsg msg, string relationType) => new((msg, true));
    }
    private sealed class BeforeCreateErrAspect(Action count) : IOnChainBeforeInitAspect, IOnNodeBeforeInitAspect, IOnCreatedAspect, IOnReloadAspect
    {
        public int Order => 3;
        public IAspect New() => new BeforeCreateErrAspect(count);
        public void OnChainBeforeInit(Config config, RuleChain def) { count(); if (def.Info.Id == "test02") throw new RuleGoException("crate error break"); }
        public void OnNodeBeforeInit(Config config, RuleNode def) => count();
        public void OnCreated(INodeCtx c) => count();
        public void OnReload(INodeCtx p, INodeCtx c) => count();
    }

    private const string LogS2 = """{"id":"s2","type":"log","name":"x","debugMode":true,"configuration":{"jsScript":"return msgType+':Success';"}}""";

    [Fact]
    public void AspectOrder()
    {
        var l = new AspectList([new NodeAspect2(), new NodeAspect1(), new ChainAspect(), new EngineAspect()]);
        Assert.Equal((1, 1, 1, 1, 1), (l.Of<IOnChainBeforeInitAspect>().Length, l.Of<IOnNodeBeforeInitAspect>().Length, l.Of<IOnCreatedAspect>().Length, l.Of<IOnReloadAspect>().Length, l.Of<IOnDestroyAspect>().Length));
        Assert.Equal((1, 1, 1), (l.Of<IStartAspect>().Length, l.Of<IEndAspect>().Length, l.Of<ICompletedAspect>().Length));
        Assert.Equal((1, 2, 1), (l.Of<IAroundAspect>().Length, l.Of<IBeforeAspect>().Length, l.Of<IAfterAspect>().Length));
        Assert.Equal(3, l.Of<IBeforeAspect>()[0].Order);
    }

    [Fact]
    public async Task EngineAspectCallbacks()
    {
        const string id = "test_engine_aspect";
        var dsl = EngineTests.RuleChainFile.Replace("\"id\": \"test01\"", $"\"id\": \"{id}\"");
        var calls = new ConcurrentQueue<string>();
        var completed = 0;
        var e = T.New(id, dsl, null, new NodeAspect2(), new NodeAspect1(), new ChainAspect(), new EngineAspect(
            c => calls.Enqueue("created:" + c.GetNodeId().Id),
            (p, c) => calls.Enqueue($"reload:{p.GetNodeId().Id}:{c.GetNodeId().Type}:{c.GetNodeId().Id}"),
            c => calls.Enqueue($"destroy:{c.GetNodeId().Type}:{c.GetNodeId().Id}"),
            () => Interlocked.Exchange(ref completed, 1)));
        Assert.Equal(["created:" + id], calls); calls.Clear();
        e.OnMsg(T.Msg("T", """{"temperature":41}"""));
        e.ReloadSelf(dsl);
        Assert.Equal([$"destroy:Chain:{id}", $"reload:{id}:Chain:{id}"], calls); calls.Clear();
        e.ReloadChild("s2", LogS2);
        Assert.Equal([$"reload:{id}:Node:s2"], calls);
        await e.StopAsync(Context.Background);
        await T.Until(() => completed == 1);
        T.Del(id);
    }

    [Fact]
    public void BeforeInitErrAspect()
    {
        const string id = "testBeforeCreateErrAspect";
        var n = 0;
        var e = T.New(id, EngineTests.RuleChainFile, null, new BeforeCreateErrAspect(() => Interlocked.Increment(ref n)));
        Assert.Equal(4, n); n = 0;
        var ex = Assert.ThrowsAny<Exception>(() => e.ReloadSelf(EngineTests.RuleChainFile.Replace("test01", "test02")));
        Assert.Equal(("crate error break", 1), (ex.Message, n)); n = 0;
        e.ReloadChild("s2", LogS2);
        Assert.Equal(2, n);
        T.Del(id);
    }

    [Fact]
    public async Task ChainAspectStartEnd()
    {
        var e = T.New("test_chain_aspect", EngineTests.RuleChainFile, null, new NodeAspect2(), new NodeAspect1(), new ChainAspect(), new EngineAspect());
        var (m, _, _) = await T.Run(e, T.Msg("T", """{"temperature":41}"""));
        Assert.Equal(("addValueOnStart", "addValueOnEnd"), (m.Metadata["key1"], m.Metadata["key2"]));
        T.Del("test_chain_aspect");
    }

    private sealed class AroundProbe(ConcurrentQueue<string> log) : IAroundAspect
    {
        public int Order => 5;
        public IAspect New() => new AroundProbe(log);
        public bool PointCut(IRuleContext ctx, RuleMsg msg, string relationType) => true;
        public async ValueTask<(RuleMsg, bool)> AroundAsync(IRuleContext ctx, RuleMsg msg, string relationType)
        {
            log.Enqueue($"{ctx.GetSelfId()} before err={ctx.GetErr() is not null}");
            await ctx.Self!.OnMsgAsync(ctx, msg);
            log.Enqueue($"{ctx.GetSelfId()} after err={ctx.GetErr() is not null}");
            if (ctx.GetSelfId() == "s2") log.Enqueue("out=" + ctx.GetOut()!.GetData());
            return (msg, false);
        }
    }

    [Fact]
    public async Task AroundAspect()
    {
        var log = new ConcurrentQueue<string>();
        const string ret = " return {'msg':msg,'metadata':metadata,'msgType':msgType};";
        var e = T.New("test_around_aspect", T.Chain("rule8848", ["""{"id":"s1","type":"jsFilter","configuration":{"jsScript":"return msg.role=='admin';"}}""", T.Js("s2", "msg.userName='NO-1';" + ret), T.Js("s3", "xx.userName='错误';" + ret), T.Js("s4", ret)],
            [("s1", "s2", "False"), ("s2", "s3", "Success"), ("s3", "s4", "Failure")]), null, new AroundProbe(log));
        e.OnMsg(T.Msg("T", """{"temperature":41}"""));
        await T.Until(() => log.Count >= 9);
        Assert.Contains("s3 before err=False", log);
        Assert.Contains("s3 after err=True", log);
        Assert.Contains("s4 before err=True", log);
        Assert.Contains("s4 after err=False", log);
        Assert.Contains("""out={"temperature":41,"userName":"NO-1"}""", log);
        T.Del("test_around_aspect");
    }

    [Fact]
    public async Task ConcurrencyLimiter()
    {
        Components.Action.FunctionsNode.Functions.Register("doSleep", async (c, m) => { await Task.Delay(200); await c.TellNext(m, RelationTypes.Success); });
        var e = T.New("testLimiterAspect", T.Chain("lim", ["""{"id":"s1","type":"functions","configuration":{"functionName":"doSleep"}}"""], []), T.Pooled(), new DebugAspect(), new ConcurrencyLimiterAspect(1));
        Task<(RuleMsg, Exception? Err, string Relation)> Go() => T.Run(e, T.Msg("T", "{}"));
        async Task Check(params (Task<(RuleMsg, Exception? Err, string Relation)> Task, string Rel)[] xs) { foreach (var (t, r) in xs) Assert.Equal(r, (await t).Relation); await Task.Delay(50); }
        await Check((Go(), RelationTypes.Success), (Go(), RelationTypes.Failure));
        await Check((Go(), RelationTypes.Success));
        e.Reload(Options.WithAspects(new DebugAspect(), new ConcurrencyLimiterAspect(2)));
        var third = (Go(), Go(), Go());
        await Check((third.Item1, RelationTypes.Success), (third.Item2, RelationTypes.Success), (third.Item3, RelationTypes.Failure));
        Assert.Same(Errors.ConcurrencyLimitReached, (await third.Item3).Err);
        e.Reload(Options.WithAspects(new DebugAspect()));
        await Check([.. Enumerable.Range(0, 10).Select(_ => (Go(), RelationTypes.Success))]);
        e.Reload(Options.WithAspects(new DebugAspect(), new ConcurrencyLimiterAspect(1)));
        await Check((Go(), RelationTypes.Success), (Go(), RelationTypes.Failure));
        T.Del("testLimiterAspect");
    }

    [Fact]
    public async Task Metrics()
    {
        var f = Components.Action.FunctionsNode.Functions;
        f.Register("doErr", async (c, m) => { await Task.Delay(100); await c.TellFailure(m, new RuleGoException("error")); });
        f.Register("doSuccess", async (c, m) => { await Task.Delay(100); await c.TellNext(m, RelationTypes.Success); });
        var e = T.New("testMetricsAspect", T.Rule("test_metrics_chain.json"), T.Pooled());
        void Two() { e.OnMsg(T.Msg("T", "{}")); e.OnMsg(T.Msg("T", "{}")); }
        void Check() { var m = e.GetMetrics()!.Get(); Assert.Equal((0L, 2L, 2L, 4L), (m.Current, m.Total, m.Failed, m.Success)); }
        Two();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(2, e.GetMetrics()!.Current);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Check();
        e.GetMetrics()!.Reset();
        Assert.Equal((0L, 0L, 0L), (e.GetMetrics()!.Total, e.GetMetrics()!.Failed, e.GetMetrics()!.Success));
        Two();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Check();
        e.Reload();
        Check();
        T.Del("testMetricsAspect");
    }

    [Fact]
    public async Task SkipFallback()
    {
        // Same scenario as Go's test with a shorter cool-down: fail three times, skip, recover after the window.
        var runs = 0;
        Components.Action.FunctionsNode.Functions.Register("alwaysFail", (c, m) => { Interlocked.Increment(ref runs); c.TellFailure(m, new RuleGoException("x")); });
        var e = T.New("testSkipFallback", T.Chain("sf", ["""{"id":"s1","type":"functions","configuration":{"functionName":"alwaysFail"}}"""], []), null, new SkipFallbackAspect { ErrorCountLimit = 3, LimitDuration = TimeSpan.FromSeconds(1) });
        for (var i = 0; i < 3; i++) await T.Run(e, T.Msg("T", "{}"));
        Assert.Equal(3, runs);
        Assert.Contains("skip fallback error", (await T.Run(e, T.Msg("T", "{}"))).Err!.Message);
        Assert.Equal(3, runs);
        await Task.Delay(1200, TestContext.Current.CancellationToken);
        await T.Run(e, T.Msg("T", "{}"));
        Assert.Equal(4, runs);
        for (var i = 0; i < 2; i++) await T.Run(e, T.Msg("T", "{}"));
        e.Reload();
        await T.Run(e, T.Msg("T", "{}"));
        Assert.Equal(7, runs);
        T.Del("testSkipFallback");
    }
}
