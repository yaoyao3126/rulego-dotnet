using RuleGo.Components.Action;
using RuleGo.Tests.Golden;
namespace RuleGo.Tests.Engine;

/// <summary>Unit tests of the builtin aspects, ported from builtin/aspect/*_test.go and builtin/funcs.</summary>
public class AspectUnitTests
{
    internal sealed class StubNodeCtx(string id, ComponentType type = ComponentType.Node) : INodeCtx
    {
        public string Type => "stub";
        public INode New() => this;
        public void Init(Config ruleConfig, Configuration configuration) { }
        public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => ValueTask.CompletedTask;
        public void Destroy() { }
        public Config Config { get; } = T.Config();
        public bool IsDebugMode => false;
        public RuleNodeId GetNodeId() => new(id, type);
        public void ReloadSelf(string def) { }
        public INodeCtx? GetNodeById(RuleNodeId nodeId) => null;
        public string Dsl() => "";
    }

    private static MockRuleContext Ctx(string chain = "chain1", string self = "node1", List<string>? failures = null) =>
        new(T.Config(), (_, r, e) => { if (r == "Failure") lock (failures ?? []) failures?.Add(e?.Message ?? ""); })
        { Chain = new StubNodeCtx(chain, ComponentType.Chain), SelfId = self, SelfNode = new StubNodeCtx(self), RunTasksInline = true };

    private static readonly RuleMsg Msg = T.Msg("TEST", "{}");

    [Fact]
    public void Debug_EmitsInAndOut()
    {
        var a = new DebugAspect();
        Assert.Equal(900, a.Order);
        Assert.NotNull(a.New());
        Assert.True(a.PointCut(null!, Msg, ""));
        var ctx = Ctx();
        Assert.Same(Msg, a.Before(ctx, Msg, "Success"));
        Assert.Same(Msg, a.After(ctx, Msg, null, "Success"));
        var err = new RuleGoException("node error");
        a.After(ctx, Msg, err, "Failure");
        Assert.Equal(("chain1", "IN", "node1", "Success", null), (ctx.DebugEvents[0].ChainId, ctx.DebugEvents[0].FlowType, ctx.DebugEvents[0].NodeId, ctx.DebugEvents[0].Relation, ctx.DebugEvents[0].Err));
        Assert.Equal("OUT", ctx.DebugEvents[1].FlowType);
        Assert.Equal(("Failure", err), (ctx.DebugEvents[2].Relation, ctx.DebugEvents[2].Err));
        var noChain = Ctx();
        noChain.Chain = null;
        a.Before(noChain, Msg, "");
        Assert.Equal("", noChain.DebugEvents.Single().ChainId);
    }

    [Fact]
    public async Task ConcurrencyLimiter_RejectsBeyondMax()
    {
        var proto = new ConcurrencyLimiterAspect(2);
        Assert.Equal(10, proto.Order);
        var a = (ConcurrencyLimiterAspect)proto.New();
        Assert.True(a.PointCut(Ctx(), Msg, ""));
        var rejected = 0;
        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            try { a.Start(Ctx(), Msg); await gate.WaitAsync(); a.Completed(Ctx(), Msg); }
            catch (RuleGoException e) { Assert.Same(Errors.ConcurrencyLimitReached, e); Interlocked.Increment(ref rejected); }
        })).ToArray();
        await T.Until(() => rejected == 1);
        gate.Release(2);
        await Task.WhenAll(tasks);
        a.Start(Ctx(), Msg);
        a.Start(Ctx(), Msg); // both slots are free again
        Assert.Throws<RuleGoException>(() => a.Start(Ctx(), Msg));
        // As in Go, an unpaired Completed takes the counter to -1, so one extra Start fits afterwards.
        var unpaired = new ConcurrencyLimiterAspect(1);
        unpaired.Completed(Ctx(), Msg);
        unpaired.Start(Ctx(), Msg);
        unpaired.Start(Ctx(), Msg);
        Assert.Throws<RuleGoException>(() => unpaired.Start(Ctx(), Msg));
    }

    [Fact]
    public void Metrics_CountsAndClones()
    {
        Assert.NotNull(new MetricsAspect().Metrics);
        var m = new EngineMetrics();
        m.IncrementTotal();
        var shared = new MetricsAspect(m);
        Assert.Same(m, shared.Metrics);
        Assert.Equal(20, shared.Order);
        Assert.True(shared.PointCut(null!, Msg, ""));
        var clone = (MetricsAspect)shared.New();
        Assert.Equal(0, clone.Metrics.Total);
        Assert.NotNull(((MetricsAspect)new MetricsAspect().New()).Metrics);
        var ctx = Ctx();
        Assert.Same(Msg, clone.Start(ctx, Msg));
        Assert.Equal((1L, 1L), (clone.Metrics.Current, clone.Metrics.Total));
        clone.End(ctx, Msg, null, "Success");
        clone.End(ctx, Msg, new RuleGoException("fail"), "Failure");
        Assert.Equal((1L, 1L), (clone.Metrics.Success, clone.Metrics.Failed));
        clone.Completed(ctx, Msg);
        Assert.Equal(0, clone.Metrics.Current);
    }

    [Fact]
    public async Task SkipFallback_ConfigBreakerRecovery()
    {
        var def = (SkipFallbackAspect)new SkipFallbackAspect().New();
        Assert.Equal((3L, TimeSpan.FromSeconds(10), 10), (def.ErrorCountLimit, def.LimitDuration, def.Order));
        var custom = (SkipFallbackAspect)new SkipFallbackAspect { ErrorCountLimit = 5, LimitDuration = TimeSpan.FromMinutes(1) }.New();
        Assert.Equal((5L, TimeSpan.FromMinutes(1)), (custom.ErrorCountLimit, custom.LimitDuration));
        Assert.True(def.PointCut(Ctx(), Msg, ""));
        var targeted = new SkipFallbackAspect { PointCutFunc = (_, _, r) => r == "True" };
        Assert.True(!targeted.PointCut(Ctx(), Msg, "False") && targeted.PointCut(Ctx(), Msg, "True"));

        var a = (SkipFallbackAspect)new SkipFallbackAspect { ErrorCountLimit = 2, LimitDuration = TimeSpan.FromMinutes(1) }.New();
        var failures = new List<string>();
        var ctx = Ctx(failures: failures);
        Assert.True((await a.AroundAsync(ctx, Msg, "Success")).Proceed);
        a.After(ctx, Msg, null, "Success");
        a.After(ctx, Msg, null, "Failure");
        Assert.True((await a.AroundAsync(ctx, Msg, "Success")).Proceed);
        a.After(ctx, Msg, null, "Failure");
        var (msg, proceed) = await a.AroundAsync(ctx, Msg, "Success");
        Assert.Same(Msg, msg);
        Assert.False(proceed);
        Assert.Equal(SkipFallbackAspect.FallbackError.Message, Assert.Single(failures));
        Assert.True((await a.AroundAsync(Ctx("chain1", "node2"), Msg, "Success")).Proceed);
        Assert.True((await a.AroundAsync(Ctx("chain2", "node1"), Msg, "Success")).Proceed);

        var fast = (SkipFallbackAspect)new SkipFallbackAspect { ErrorCountLimit = 1, LimitDuration = TimeSpan.FromMilliseconds(50) }.New();
        fast.After(ctx, Msg, null, "Failure");
        Assert.False((await fast.AroundAsync(ctx, Msg, "Success")).Proceed);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.True((await fast.AroundAsync(ctx, Msg, "Success")).Proceed);
    }

    [Fact]
    public async Task SkipFallback_ReloadDestroyAndConcurrency()
    {
        var a = (SkipFallbackAspect)new SkipFallbackAspect { ErrorCountLimit = 1, LimitDuration = TimeSpan.FromMinutes(1) }.New();
        var ctx = Ctx();
        async Task<bool> Open() => !(await a.AroundAsync(Ctx(), Msg, "Success")).Proceed;
        a.After(ctx, Msg, null, "Failure");
        Assert.True(await Open());
        a.OnReload(new StubNodeCtx("chain1", ComponentType.Chain), new StubNodeCtx("node1"));
        Assert.False(await Open());
        a.OnReload(new StubNodeCtx("unknown", ComponentType.Chain), new StubNodeCtx("node1"));
        a.After(ctx, Msg, null, "Failure");
        a.OnReload(new StubNodeCtx("x"), new StubNodeCtx("chain1", ComponentType.Chain));
        Assert.False(await Open());
        a.After(ctx, Msg, null, "Failure");
        a.OnDestroy(new StubNodeCtx("node1"));
        Assert.True(await Open());
        a.OnDestroy(new StubNodeCtx("chain1", ComponentType.Chain));
        Assert.False(await Open());

        var many = (SkipFallbackAspect)new SkipFallbackAspect { ErrorCountLimit = 20, LimitDuration = TimeSpan.FromMinutes(1) }.New();
        await Task.WhenAll(Enumerable.Range(0, 19).Select(_ => Task.Run(() => many.After(Ctx(), Msg, null, "Failure"))));
        Assert.True((await many.AroundAsync(Ctx(), Msg, "Success")).Proceed);
        many.After(Ctx(), Msg, null, "Failure");
        Assert.False((await many.AroundAsync(Ctx(), Msg, "Success")).Proceed);
    }

    private static RuleChain LogChain(string handler = "", params string[] events)
    {
        var c = new Configuration();
        if (handler.Length > 0) c[Keys.LogHandler] = handler;
        if (events.Length > 0) c[Keys.LogEvents] = events.Cast<object?>().ToList();
        return new() { Info = new() { Id = "chain1", Configuration = c } };
    }

    private static RuleNode LogNode(string before = "", string after = "") => new() { Id = "node1", Name = "N1", LogConfig = new() { Before = before, After = after } };

    private static BusinessLogAspect Blog(string before, string after, string handler = "", params string[] events)
    {
        var a = (BusinessLogAspect)new BusinessLogAspect().New();
        a.OnChainBeforeInit(T.Config(), LogChain(handler, events));
        if (before.Length > 0 || after.Length > 0) a.OnNodeBeforeInit(T.Config(), LogNode(before, after));
        return a;
    }

    [Fact]
    public void BusinessLog_PointCutAndNodeEvents()
    {
        Assert.Equal(950, new BusinessLogAspect().Order);
        var none = Blog("", "");
        Assert.False(none.PointCut(Ctx(), Msg, ""));
        none.OnNodeBeforeInit(T.Config(), new RuleNode { Id = "node2", Name = "N2" });
        Assert.False(none.PointCut(Ctx(), Msg, ""));
        Assert.True(Blog("b", "").PointCut(Ctx(), Msg, ""));
        Assert.True(Blog("", "", "", "chainEnd").PointCut(Ctx("chain1", "other"), Msg, ""));
        Assert.False(Blog("", "", "", "nodeError").PointCut(Ctx(), Msg, ""));

        var msg = T.Msg("TEST", "hello", T.Md(("k", "v")));
        var ctx = Ctx();
        var a = Blog("enter ${metadata.k}", "leave");
        a.Before(ctx, msg, "");
        a.After(ctx, msg, null, "Success");
        Assert.Equal(2, ctx.DebugEvents.Count);
        var (inEvt, outEvt) = (ctx.DebugEvents[0].Msg, ctx.DebugEvents[1].Msg);
        Assert.Equal(("enter v", "in", "node1", "N1", "1", "log", "LOG"), (inEvt.GetData(), inEvt.Metadata.GetValue("phase"), inEvt.Metadata.GetValue("nodeId"),
            inEvt.Metadata.GetValue("nodeName"), inEvt.Metadata.GetValue("_logEvent"), inEvt.Type, ctx.DebugEvents[0].FlowType.ToUpperInvariant()));
        Assert.Equal(("leave", "out", "Success"), (outEvt.GetData(), outEvt.Metadata.GetValue("phase"), outEvt.Metadata.GetValue("relationType")));

        ctx = Ctx();
        a = Blog("b", "");
        a.Before(ctx, msg, "");
        a.After(ctx, msg, null, "Success");
        Assert.Single(ctx.DebugEvents);

        ctx = Ctx();
        var fail = T.Msg("TEST", "hello", T.Md(("errorMsg", "boom")));
        Blog("", "fail:${metadata.errorMsg}").After(ctx, fail, new RuleGoException("boom"), "Failure");
        var e = Assert.Single(ctx.DebugEvents).Msg;
        Assert.Equal(("fail:boom", "boom", "Failure"), (e.GetData(), e.Metadata.GetValue("error"), e.Metadata.GetValue("relationType")));

        ctx = Ctx();
        a = Blog("b", "a", "", "chainEnd");
        var evt = T.Msg("TEST", "x", T.Md(("_logEvent", "1")));
        a.Before(ctx, evt, "");
        a.After(ctx, evt, new RuleGoException("e"), "Failure");
        a.End(ctx, evt, null, "Success");
        Assert.Empty(ctx.DebugEvents);
    }

    [Fact]
    public void BusinessLog_ChainEnd_RenderFallback_GlobalMasked()
    {
        var msg = T.Msg("TEST", "x");
        var ctx = Ctx();
        var a = Blog("", "", "", "chainEnd");
        a.End(ctx, msg, null, "Success");
        a.End(ctx, msg, new RuleGoException("boom"), "Failure");
        Assert.Equal(2, ctx.DebugEvents.Count);
        var (ok, bad) = (ctx.DebugEvents[0].Msg, ctx.DebugEvents[1].Msg);
        Assert.Equal(("x", "chain", "end", "Success", ""), (ok.GetData(), ok.Metadata.GetValue("scope"), ok.Metadata.GetValue("phase"), ok.Metadata.GetValue("relationType"), ok.Metadata.GetValue("error")));
        Assert.Equal(("x", "boom", "Failure"), (bad.GetData(), bad.Metadata.GetValue("error"), bad.Metadata.GetValue("relationType")));
        ctx = Ctx();
        Blog("", "").End(ctx, msg, null, "Success");
        Assert.Empty(ctx.DebugEvents);

        ctx = Ctx();
        Blog("raw ${int('abc')}", "").Before(ctx, msg, "");
        var r = Assert.Single(ctx.DebugEvents).Msg;
        Assert.Equal("raw ${int('abc')}", r.GetData());
        Assert.NotEqual("", r.Metadata.GetValue("renderError"));

        ctx = Ctx();
        ctx.Global = new() { ["apiKey"] = "sk-secret-123", ["env"] = "prod" };
        Blog("env=${global.env} key=${global.apiKey} k=${metadata.k}", "").Before(ctx, T.Msg("TEST", "d", T.Md(("k", "v"))), "");
        Assert.Equal("env=*** key=*** k=v", Assert.Single(ctx.DebugEvents).Msg.GetData());
    }

    [Fact]
    public async Task BusinessLog_DispatchesToHandlerChain()
    {
        var received = new List<RuleMsg>();
        FunctionsNode.Functions.Register("aspectBlogCollect", (c, m) => { lock (received) received.Add(m); c.TellSuccess(m); });
        var pool = new RuleEnginePool();
        var handler = pool.New("handler1", T.Chain("handler1", ["""{"id":"c","type":"functions","configuration":{"functionName":"aspectBlogCollect"}}"""], []), Options.WithConfig(T.Config()));
        var main = pool.New("main", T.Chain("main", [T.Js("node1")], []), Options.WithConfig(T.Config()));
        var ctx = Ctx();
        ctx.Chain = main.RootRuleChainCtx;
        Blog("b", "", "handler1").Before(ctx, T.Msg("TEST", "d"), "");
        await T.Until(() => { lock (received) return received.Count == 1; });
        Assert.Equal("log", received[0].Type);
        pool.Del("handler1");
        Blog("b", "", "handler1").Before(ctx, T.Msg("TEST", "d"), ""); // a missing handler drops the event
        ctx.Chain = new StubNodeCtx("chain1", ComponentType.Chain);
        Blog("b", "", "handler1").Before(ctx, T.Msg("TEST", "d"), ""); // no chain context: nothing to dispatch to
        Assert.Equal(3, ctx.DebugEvents.Count);
        pool.Stop();
        _ = handler;
    }

    [Fact]
    public void Funcs_EscapeAndRegistries()
    {
        var escape = (Func<string, string>)BuiltinFuncs.Template.Get("escape")!;
        Assert.Equal("hello\\\\world", escape("hello\\world"));
        Assert.Equal("hello\\\"world\\\"", escape("hello\"world\""));
        Assert.Equal("a\\nb\\rc\\td", escape("a\nb\rc\td"));
        Assert.Equal("complex\\\\\\\"\\n\\r\\tstring", escape("complex\\\"\n\r\tstring"));
        foreach (var map in (FuncMap[])[BuiltinFuncs.Template, BuiltinFuncs.Script])
        {
            map.RegisterAll([KeyValuePair.Create<string, object>("test", (Func<int, int>)(a => a + 1))]);
            map.Register("test2", (Func<int, int>)(a => a + 1));
            Assert.True(map.GetAll().ContainsKey("test") && map.GetAll().ContainsKey("test2"));
            Assert.Equal(map.GetAll().Count, map.Names().Count);
            map.UnRegister("test");
            Assert.True(map.Get("test") is null && map.Get("test2") is not null);
            map.UnRegister("test2");
            Assert.Null(map.Get("test2"));
        }
        var plain = new FuncMap();
        plain.RegisterAll([KeyValuePair.Create<string, object>("test1", "test1"), KeyValuePair.Create<string, object>("test2", "test2")]);
        Assert.All(plain.GetAll(), p => Assert.Equal(p.Key, p.Value));
        Assert.Equal(2, plain.Names().Count);
    }

    [Fact]
    public async Task EndpointAspect_DisabledDefaultTargetAndRemoval()
    {
        var port = Endpoints.Net.Port();
        var endpoint = """{"id":"ep","type":"endpoint/http","configuration":{"server":"127.0.0.1:PORT"},"routers":[{"id":"r","params":["GET"],"from":{"path":"/t"},"to":{"wait":true,"processors":["responseToBody"]}}]}""".Replace("PORT", port.ToString());
        string Dsl(bool withEndpoint) => """
            {"ruleChain":{"id":"ep_aspect","root":true},"metadata":{"endpoints":[EP],
              "nodes":[{"id":"a","type":"jsTransform","configuration":{"jsScript":"return {'msg':{'ok':1},'metadata':metadata,'msgType':msgType};"}}]}}
            """.Replace("EP", withEndpoint ? endpoint : "");
        Assert.Equal(900, new EndpointAspect().Order);
        var off = new RuleEngine("ep_off", Dsl(true), Options.WithConfig(T.Config(c => { c.Logger = null; c.EndpointEnabled = false; })));
        Assert.False(off.RootRuleChainCtx!.Resources.TryLookup("ep", out _));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => new HttpClient().GetStringAsync($"http://127.0.0.1:{port}/t", TestContext.Current.CancellationToken));
        await off.StopAsync();

        var e = T.New("ep_aspect", Dsl(true), T.Config(c => c.Logger = null));
        using var http = new HttpClient();
        // A router without a target runs its own chain.
        Assert.Equal("""{"ok":1}""", await http.GetStringAsync($"http://127.0.0.1:{port}/t", TestContext.Current.CancellationToken));
        Assert.True(e.RootRuleChainCtx!.Resources.TryLookup("ep", out _));
        e.ReloadSelf(Dsl(false));
        Assert.False(e.RootRuleChainCtx.Resources.TryLookup("ep", out _));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync($"http://127.0.0.1:{port}/t", TestContext.Current.CancellationToken));
        e.ReloadSelf(Dsl(true));
        Assert.Equal("""{"ok":1}""", await http.GetStringAsync($"http://127.0.0.1:{port}/t", TestContext.Current.CancellationToken));
        T.Del("ep_aspect");
        Assert.False(e.RootRuleChainCtx.Resources.TryLookup("ep", out _));
    }
}
