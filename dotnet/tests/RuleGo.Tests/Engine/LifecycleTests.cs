using System.Diagnostics;
using RuleGo.Components.Action;
namespace RuleGo.Tests.Engine;

/// <summary>Ported from engine_test.go: run logs, graceful shutdown, reload and backpressure.</summary>
public class LifecycleTests
{
    static LifecycleTests()
    {
        void Sleep(string name, int ms) => FunctionsNode.Functions.Register(name, async ValueTask (c, m) => { await Task.Delay(ms); await c.TellSuccess(m); });
        Sleep("lcFast", 10);
        Sleep("lc100", 100);
        Sleep("lc500", 500);
        Sleep("lcSlow", 2000);
        Sleep("lc15s", 15000);
        FunctionsNode.Functions.Register("lcAware", async ValueTask (c, m) =>
        {
            for (var i = 0; i < 50; i++)
            {
                await Task.Delay(100);
                if (c.Context.IsDone) { await c.DoOnEnd(m, c.Context.Err, "Failure"); return; }
            }
            await c.TellSuccess(m);
        });
        FunctionsNode.Functions.Register("lcUserAware", async ValueTask (c, m) =>
        {
            if (c.Context.Value("user_key") is null) { await c.DoOnEnd(m, new RuleGoException("user context not preserved"), "Failure"); return; }
            for (var i = 0; i < 50; i++)
            {
                if (c.Context.IsDone) { await c.DoOnEnd(m, c.Context.Err, "Failure"); return; }
                await Task.Delay(100);
            }
            await c.TellSuccess(m);
        });
        FunctionsNode.Functions.Register("lcVerySlow", async ValueTask (c, m) =>
        {
            for (var i = 0; i < 50; i++)
            {
                if (c.Context.IsDone) { await Task.Delay(350); await c.DoOnEnd(m, c.Context.Err, "Failure"); return; }
                await Task.Delay(100);
            }
            await c.TellSuccess(m);
        });
    }

    private static string Fn(string f, string id = "fn") => T.Chain(id, ["""{"id":"s1","type":"functions","configuration":{"functionName":"F"}}""".Replace("F\"", f + "\"")], []);
    private static RuleEngine Engine(string f) => new(T.Id(), Fn(f), Options.WithConfig(T.Config(c => c.Logger = null)));
    private static RuleMsg Msg(string data = "{}") => T.Msg("TEST", data);
    private static async Task<TimeSpan> Stop(RuleEngine e, int ms)
    {
        var sw = Stopwatch.StartNew();
        using var t = Context.Background.WithTimeout(TimeSpan.FromMilliseconds(ms));
        await e.StopAsync(t.Context);
        return sw.Elapsed;
    }

    // ---- global run log ----
    private static string LogChain(string level = "") => T.Chain("r1", ["""{"id":"s1","type":"jsFilter","configuration":{"jsScript":"return msg.temperature>10;"}}""", T.Js("s2", "msgType='TEST_MSG_TYPE'; return {'msg':msg,'metadata':metadata,'msgType':msgType};")],
        [("s1", "s2", "True")], level.Length > 0 ? $$""","additionalInfo":{"runLogMode":"{{level}}"}""" : "");

    [Theory]
    [InlineData("detail", "", 2)]
    [InlineData("summary", "", 0)]
    [InlineData("off", "", 0)]
    [InlineData("detail", "summary", 0)]
    [InlineData("off", "detail", 2)]
    [InlineData("verbose", "", 0)]
    public async Task GlobalRunLog_Level(string global, string chainLevel, int logs)
    {
        RuleChainRunSnapshot? snap = null;
        var config = T.Config(c => { c.Logger = null; c.RunLogMode = global; c.OnRuleChainCompleted = (_, s) => snap = s; });
        if (global == "verbose") Assert.Equal("off", config.RunLogMode);
        var e = T.New(T.Id(), LogChain(chainLevel), config);
        await e.OnMsgAndWaitAsync(T.Msg("M", """{"temperature":41}"""));
        await T.Until(() => snap is not null);
        Assert.Equal(logs, snap!.Logs.Count);
        T.Del(e.Id);
    }

    [Fact]
    public async Task GlobalRunLog_PerCallPriority_And_Concurrent()
    {
        var global = 0;
        var e = T.New(T.Id(), LogChain(), T.Config(c => { c.RunLogMode = "detail"; c.OnRuleChainCompleted = (_, s) => { Assert.Equal(2, s.Logs.Count); Interlocked.Increment(ref global); }; }));
        RuleChainRunSnapshot? snap = null;
        await e.OnMsgAndWaitAsync(T.Msg("M", """{"temperature":41}"""), Options.OnRuleChainCompleted((_, s) => snap = s));
        await T.Until(() => snap is not null);
        Assert.Equal((0, 2), (global, snap!.Logs.Count));
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => e.OnMsgAndWaitAsync(T.Msg("M", """{"temperature":41}"""))));
        await T.Until(() => global == 50);
        T.Del(e.Id);
    }

    // ---- graceful shutdown ----
    [Fact]
    public async Task CounterReturnsToZero_And_StopIsQuickWhenIdle()
    {
        var e = Engine("lc100");
        Parallel.For(0, 10, _ => e.OnMsg(Msg()));
        await T.Until(() => e.Shutdown.ActiveOperations == 0);
        Assert.True(await Stop(e, 3000) < TimeSpan.FromMilliseconds(500));
        Assert.True(e.IsShuttingDown);
    }

    [Fact]
    public async Task StopWaitsForActiveMessages()
    {
        var e = Engine("lcSlow");
        var done = 0;
        for (var i = 0; i < 3; i++) e.OnMsg(Msg(), Options.OnEnd((_, _, err, r) => { if (err is null && r == "Success") Interlocked.Increment(ref done); }));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.True(e.Shutdown.ActiveOperations > 0);
        var elapsed = await Stop(e, 8000);
        Assert.InRange(elapsed.TotalSeconds, 1, 5);
        Assert.Equal(3, done);
        Assert.True(e.Shutdown.ActiveOperations <= 0);
    }

    [Fact]
    public async Task StopHonoursTimeout_ThenCancelsContext()
    {
        var e = Engine("lcVerySlow");
        (Exception? Err, string Rel)? end = null;
        e.OnMsg(Msg(), Options.OnEnd((_, _, err, r) => end = (err, r)));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var elapsed = await Stop(e, 1000);
        Assert.InRange(elapsed.TotalMilliseconds, 950, 2000);
        await T.Until(() => end is not null);
        Assert.Equal("Failure", end!.Value.Rel);
        Assert.Contains("context canceled", end.Value.Err!.Message);
        await T.Until(() => e.Shutdown.ActiveOperations <= 0);
    }

    [Fact]
    public async Task ShutdownCancelsEvenWithUserContext()
    {
        var e = Engine("lcUserAware");
        (Exception? Err, string Rel)? end = null;
        e.OnMsg(Msg(), Options.WithContext(Context.Background.WithValue("user_key", "v")), Options.OnEnd((_, _, err, r) => end = (err, r)));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.InRange((await Stop(e, 1000)).TotalMilliseconds, 950, 2000);
        await T.Until(() => end is not null);
        Assert.Equal("Failure", end!.Value.Rel);
        Assert.Contains("context canceled", end.Value.Err!.Message);
    }

    [Fact]
    public async Task ShortProcessCompletesDuringShutdown()
    {
        var e = Engine("lc500");
        string? rel = null;
        e.OnMsg(Msg(), Options.OnEnd((_, _, _, r) => rel = r));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.InRange((await Stop(e, 2000)).TotalMilliseconds, 300, 1500);
        Assert.Equal("Success", rel);
    }

    [Fact]
    public async Task RejectsMessagesAfterShutdown()
    {
        var e = Engine("lcFast");
        await T.Run(e, Msg());
        await Stop(e, 1000);
        for (var i = 0; i < 5; i++)
        {
            var (_, err, rel) = await T.Run(e, Msg());
            Assert.Equal("Failure", rel);
            Assert.True(Errors.Is(err, Errors.EngineShuttingDown));
        }
        Assert.Equal("engine is shutting down", Assert.ThrowsAny<Exception>(() => e.ReloadChild("s1", "{")).Message);
    }

    [Fact]
    public async Task ConcurrentStopAndReload_And_ConcurrentOnMsgAndStop()
    {
        var e = Engine("lc500");
        for (var i = 0; i < 3; i++) e.OnMsg(Msg());
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var stop = Stop(e, 3000);
        var reload = Task.Run(() => { try { e.ReloadSelf(Fn("lc500")); } catch (RuleGoException) { } }, TestContext.Current.CancellationToken);
        await Task.WhenAll(stop, reload).WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        Assert.True(e.IsShuttingDown);

        for (var attempt = 0; attempt < 30; attempt++)
        {
            var x = Engine("lcFast");
            var send = Task.Run(() => x.OnMsg(Msg()), TestContext.Current.CancellationToken);
            var elapsed = await Stop(x, 2000);
            await send;
            Assert.True(elapsed < TimeSpan.FromMilliseconds(1800), $"active counter leaked: {elapsed}");
        }
    }

    // ---- reload ----
    [Fact]
    public async Task ReloadWaitsForActiveMessages_And_MessagesWaitForReload()
    {
        var e = Engine("lc500");
        string? rel = null;
        e.OnMsg(Msg(), Options.OnEnd((_, _, _, r) => rel = r));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var sw = Stopwatch.StartNew();
        var reload = Task.Run(() => e.ReloadSelf(Fn("lcFast")), TestContext.Current.CancellationToken);
        await T.Until(() => e.GetReloadWaitersStats().IsReloading);
        // Sent mid-reload: must wait, then run on the new chain.
        var during = Enumerable.Range(0, 3).Select(_ => T.Run(e, Msg())).ToArray();
        await reload;
        Assert.True(sw.ElapsedMilliseconds >= 300);
        Assert.Equal("Success", rel);
        foreach (var r in await Task.WhenAll(during)) Assert.Equal(("Success", null), (r.Relation, r.Err));
        Assert.False(e.GetReloadWaitersStats().IsReloading);
        Assert.Equal("Success", (await T.Run(e, Msg())).Relation);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => e.ReloadSelf(Fn("lcFast")))));
        Assert.Equal("Success", (await T.Run(e, Msg())).Relation);
    }

    [Fact]
    public async Task ReloadGivesUpWaitingAfterTenSeconds()
    {
        var e = Engine("lc15s");
        e.OnMsg(Msg());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        var sw = Stopwatch.StartNew();
        await Task.Run(() => e.ReloadSelf(Fn("lc15s")), TestContext.Current.CancellationToken);
        Assert.InRange(sw.Elapsed.TotalSeconds, 9, 12);
    }

    [Fact]
    public async Task ReloadBackpressure()
    {
        var e = new RuleEngine(T.Id(), Fn("lc500"), Options.WithConfig(T.Config(c => c.Logger = null)), Options.WithMaxReloadWaiters(5));
        Assert.Equal((5L, 0L, false), e.GetReloadWaitersStats());
        e.OnMsg(Msg());
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var reload = Task.Run(() => e.ReloadSelf(Fn("lcFast")), TestContext.Current.CancellationToken);
        await T.Until(() => e.GetReloadWaitersStats().IsReloading);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => T.Run(e, Msg())));
        Assert.Equal(5, results.Count(r => Errors.Is(r.Err, Errors.EngineReloadBackpressureLimit)));
        Assert.Equal(5, results.Count(r => r.Relation == "Success"));
        await reload;
        Assert.Equal((5L, 0L, false), e.GetReloadWaitersStats());

        var off = new RuleEngine(T.Id(), Fn("lc100"), Options.WithConfig(T.Config(c => c.Logger = null)), Options.WithMaxReloadWaiters(0));
        off.OnMsg(Msg());
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var r2 = Task.Run(() => off.ReloadSelf(Fn("lcFast")), TestContext.Current.CancellationToken);
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => T.Run(off, Msg())));
        Assert.All(all, r => Assert.Equal("Success", r.Relation));
        await r2;
    }

    [Fact]
    public async Task ConcurrentGetEnvAndForMetadata()
    {
        // TestConcurrentGetEnv / TestForNodeConcurrentMetadataAccess: shared message, many readers and writers.
        var e = T.New(T.Id(), T.Chain("for", ["""{"id":"f","type":"for","configuration":{"range":"1..20","do":"t","mode":1}}""", T.Js("t", "metadata['i'+metadata._loopIndex]=metadata._loopIndex;msg={'v':metadata._loopIndex};return {'msg':msg,'metadata':metadata,'msgType':msgType};")], []));
        var msg = T.Msg("M", "{}", T.Md(("k", "v")));
        var all = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => T.Run(e, msg)));
        Assert.All(all, r =>
        {
            Assert.Equal("Success", r.Relation);
            Assert.Equal(20, ((List<object?>)GoJson.Parse(r.Msg.GetData())!).Count);
            Assert.Equal("v", r.Msg.Metadata.GetValue("k"));
        });
        Assert.Equal("", msg.Metadata.GetValue("i3"));
        T.Del(e.Id);
    }
}
