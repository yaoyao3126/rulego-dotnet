namespace RuleGo.Tests.Types;

/// <summary>Ported from api/types: messages, metadata, shared data, lockers, guards, status and metrics.</summary>
public class TypesTests
{
    [Fact]
    public async Task Metadata_CopyOnWrite()
    {
        var md = T.Md(("key1", "value1"));
        var (a, b) = (md.Copy(), md.Copy());
        a.PutValue("key1", "modified1");
        a.PutValue("key3", "x");
        Assert.Equal(("value1", "value1", "modified1"), (md.GetValue("key1"), b.GetValue("key1"), a.GetValue("key1")));
        Assert.True(!md.Has("key3") && !b.Has("key3") && a.Has("key3"));
        a.ReplaceAll([KeyValuePair.Create("new", "n")]);
        Assert.True(!a.Has("key1") && a.Count == 1 && md.Count == 1);
        b.Clear();
        Assert.Equal((0, "value1"), (b.Count, md.GetValue("key1")));
        md.Delete("key1");
        Assert.False(md.Has("key1"));
        var shared = T.Md(("k", "v"));
        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
        {
            var c = shared.Copy();
            for (var j = 0; j < 100; j++) c.PutValue($"{i}-{j}", "x");
            Assert.Equal(101, c.Count);
        })));
        Assert.Equal(1, shared.Count);
    }

    [Fact]
    public void Msg_CopyIsIndependent()
    {
        var m = T.Msg("T", "original");
        Assert.True(m.Id.Length > 0 && m.Ts > 0);
        var (a, b) = (m.Copy(), m.Copy());
        a.SetData("a");
        b.SetBytes("b"u8.ToArray());
        Assert.Equal(("original", "a", "b"), (m.GetData(), a.GetData(), b.GetData()));
        Assert.Equal(m.Id, a.Id);
        var bytes = RuleMsg.FromBytes(12345, "B", DataTypes.Binary, null, [1, 2]);
        Assert.Equal((12345L, "BINARY", 2), (bytes.Ts, bytes.DataType, bytes.GetBytes().Length));
        Assert.Equal("", new RuleMsg().GetData());
        Assert.Empty((Dict)new RuleMsg().GetJsonData()!);
    }

    [Fact]
    public async Task SharedData_RefCountsAndConcurrency()
    {
        var s = SharedData.FromText("test data");
        Assert.Equal((1L, 9, false), (s.GetRefCount(), s.Length, s.IsEmpty));
        var c = s.Copy();
        Assert.Equal((2L, 2L), (s.GetRefCount(), c.GetRefCount()));
        c.Set("modified");
        Assert.Equal(("test data", "modified", 1L, 1L), (s.Get(), c.Get(), s.GetRefCount(), c.GetRefCount()));
        var mutable = s.GetMutableBytes();
        mutable[0] = (byte)'X';
        Assert.Equal("test data", s.Get());
        Assert.True(SharedData.FromText("").IsEmpty);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() =>
        {
            var x = s.Copy();
            for (var j = 0; j < 200; j++) { x.Set($"{i}-{j}"); Assert.Equal($"{i}-{j}", x.Get()); var y = x.Copy(); y.SetBytes([1]); Assert.Equal($"{i}-{j}", x.Get()); }
        })));
        Assert.Equal("test data", s.Get());
    }

    [Fact]
    public void Msg_JsonCacheSharedAndInvalidated()
    {
        var m = T.Msg("T", """{"test":"data"}""");
        var d1 = m.GetJsonData();
        Assert.Same(d1, m.GetJsonData());
        var c = m.Copy();
        Assert.Same(d1, c.GetJsonData());
        c.SetData("""{"test":"modified"}""");
        Assert.Equal("modified", ((Dict)c.GetJsonData()!)["test"]);
        Assert.Same(d1, m.GetJsonData());
        m.SetBytes("[\"apple\",{\"name\":\"Alice\"},3]"u8.ToArray());
        Assert.Equal("apple", ((List<object?>)m.GetJsonData()!)[0]);
        m.SetData("");
        Assert.Empty((Dict)m.GetJsonData()!);
        m.SetData("{bad");
        Assert.ThrowsAny<RuleGoException>(() => m.GetJsonData());
        m.SetData("""{"valid":"json"}""");
        Assert.Equal("json", ((Dict)m.GetJsonData()!)["valid"]);
    }

    [Theory]
    [InlineData("TEXT", "48656c6c6f2c20e4b896e7958c21", "Hello, 世界!")]
    [InlineData("JSON", "7b2261223a317d", "{\"a\":1}")]
    [InlineData("BINARY", "ffd8ffe000104a46", null)]
    [InlineData("TEXT", "fffefd00ff", null)]
    public void Msg_JsonRoundTrip(string dataType, string hex, string? text)
    {
        var bytes = Convert.FromHexString(hex);
        var m = RuleMsg.FromBytes(1640995200000, "TEST_TYPE", dataType, T.Md(("key1", "value1")), bytes);
        m.Id = "test-msg-id";
        var json = GoJson.Serialize(m);
        Assert.Contains("\"ts\":1640995200000", json);
        Assert.Contains("\"id\":\"test-msg-id\"", json);
        Assert.Contains($"\"dataType\":\"{dataType}\"", json);
        Assert.Contains("\"key1\":\"value1\"", json);
        Assert.Contains(text is null ? $"\"data\":\"{hex}\"" : $"\"data\":{GoJson.Serialize(text)}", json);
        var back = GoJson.Deserialize<RuleMsg>(json)!;
        Assert.Equal((m.Ts, m.Id, m.Type, m.DataType, "value1"), (back.Ts, back.Id, back.Type, back.DataType, back.Metadata.GetValue("key1")));
        if (text is not null || dataType == "BINARY") Assert.Equal(bytes, back.GetBytes());
        Assert.Contains("\"metadata\":{}", GoJson.Serialize(RuleMsg.New("T", "JSON", null, "x")));
    }

    /// <summary>Go TestRuleMsgZeroCopyAndSharedData: one SharedData behind several messages, copy-on-write on change.</summary>
    [Fact]
    public void Msg_SharedDataAcrossMessages()
    {
        var msg = T.Msg("TEST", "");
        msg.SetData("Zero Copy Test Data");
        Assert.Equal("Zero Copy Test Data", msg.GetData());
        Assert.Equal("Zero Copy Test Data"u8.ToArray(), msg.GetBytes());
        msg.SetBytes("byte data"u8.ToArray());
        Assert.Equal("byte data", msg.GetData());

        var msg2 = T.Msg("TEST", "Original Data");
        var shared = msg2.Data!;
        Assert.Equal(("Original Data", 1L), (shared.Get(), shared.GetRefCount()));
        var mutable = shared.GetMutableBytes();
        mutable[0] = (byte)'M';
        Assert.Equal("Original Data", msg2.GetData()); // a mutable copy: nothing changes until it is set back
        shared.SetBytes(mutable);
        Assert.Equal("Mriginal Data", msg2.GetData());

        var msg3 = T.Msg("TEST2", "");
        msg3.Data = shared.Copy();
        Assert.Equal(("Mriginal Data", 2L), (msg3.GetData(), shared.GetRefCount()));
        msg3.SetData("Modified Data");
        Assert.Equal(("Mriginal Data", "Modified Data", 1L), (msg2.GetData(), msg3.GetData(), shared.GetRefCount()));
        msg2.Data = null;
        Assert.Equal("", msg2.GetData());
    }

    [Fact]
    public void Msg_HopsAreSharedByCopies()
    {
        var m = T.Msg("T", "x");
        for (var i = 0; i < 3; i++) Assert.False(m.BumpHops(3).Exceeded);
        var c = m.Copy();
        Assert.Equal((true, true), c.BumpHops(3));
        Assert.Equal((true, false), m.BumpHops(3));
        Assert.Equal(0, T.Msg("T", "x").Hops);
    }

    // ---- lockers ----
    private static readonly Context Bg = Context.Background;

    [Fact]
    public async Task LocalLocker_TokensExpiryRetryBlocking()
    {
        var l = new LocalLocker();
        var t1 = await l.TryLockAsync(Bg, "k1", TimeSpan.FromMinutes(1));
        Assert.NotNull(t1);
        Assert.Null(await l.TryLockAsync(Bg, "k1", TimeSpan.FromMinutes(1)));
        Assert.NotNull(await l.TryLockAsync(Bg, "k2", TimeSpan.FromMinutes(1)));
        Assert.True(Errors.Is(await Record.ExceptionAsync(() => l.UnlockAsync(Bg, "k1", "wrong")), Errors.LockNotHeld));
        var waiting = l.LockAsync(Bg, "k1", TimeSpan.FromMinutes(1));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        await l.UnlockAsync(Bg, "k1", t1!);
        Assert.NotEqual(t1, await waiting.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        Assert.NotNull(await l.TryLockAsync(Bg, "short", TimeSpan.FromMilliseconds(30)));
        await Task.Delay(60, TestContext.Current.CancellationToken);
        Assert.NotNull(await l.TryLockAsync(Bg, "short", TimeSpan.FromMinutes(1)));
        Assert.NotEmpty(await l.LockWithRetryAsync(Bg, "r", TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(5), 3));
        await Assert.ThrowsAnyAsync<Exception>(() => l.LockWithRetryAsync(Bg, "r", TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(5), 2));
        var wins = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(async () => { if (await l.TryLockAsync(Bg, "same", TimeSpan.FromMinutes(1)) is not null) Interlocked.Increment(ref wins); })));
        Assert.Equal(1, wins);
        using var h = Bg.WithCancel();
        var cancelled = l.LockAsync(h.Context, "same", TimeSpan.FromMinutes(1));
        h.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => cancelled);
    }

    private sealed class StubLocker : ILocker
    {
        public readonly List<string> Keys = [];
        public bool Fail;
        private readonly HashSet<string> _held = [];
        public Task<string> LockAsync(Context ctx, string key, TimeSpan e) => throw new NotSupportedException();
        public Task UnlockAsync(Context ctx, string key, string token) { _held.Remove(key); return Task.CompletedTask; }
        public Task<string?> TryLockAsync(Context ctx, string key, TimeSpan e)
        {
            if (Fail) throw new RuleGoException("backend unavailable");
            Keys.Add(key);
            return Task.FromResult(_held.Add(key) ? "token" : null);
        }
        public Task<string> LockWithRetryAsync(Context ctx, string key, TimeSpan e, TimeSpan i, int n) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OnceGuard()
    {
        var none = new OnceGuard(T.Config(), "s");
        Assert.True(await none.AllowAsync(Bg, "1") && await none.AllowAsync(Bg, "1"));
        var l = new StubLocker();
        var config = T.Config(c => { c.Locker = l; c.Logger = null; });
        var g = new OnceGuard(config, "schedule:o1:ep1:r1");
        Assert.True(await g.AllowAsync(Bg, "1000"));
        Assert.False(await g.AllowAsync(Bg, "1000"));
        Assert.True(await g.AllowAsync(Bg, "1001"));
        Assert.Equal("rulego:once:schedule:o1:ep1:r1:1000", l.Keys[0]);
        Assert.True(await new OnceGuard(config, "schedule:o2:ep1:r1").AllowAsync(Bg, "1000"));
        l.Fail = true;
        Assert.False(await g.AllowAsync(Bg, "9"));
        Assert.True(await new OnceGuard(config, "x", failOpen: true).AllowAsync(Bg, "9"));
        Assert.Equal("schedule:o:e", RuleGo.Types.OnceGuard.Scope("schedule", "o", "", "e"));
    }

    private sealed class Flaky : ILocker, ILeaseRenewer
    {
        private readonly LocalLocker _l = new();
        public volatile bool FailRenew;
        public Task<string> LockAsync(Context c, string k, TimeSpan e) => _l.LockAsync(c, k, e);
        public Task UnlockAsync(Context c, string k, string t) => _l.UnlockAsync(c, k, t);
        public Task<string?> TryLockAsync(Context c, string k, TimeSpan e) => _l.TryLockAsync(c, k, e);
        public Task<string> LockWithRetryAsync(Context c, string k, TimeSpan e, TimeSpan i, int n) => _l.LockWithRetryAsync(c, k, e, i, n);
        public Task<bool> RenewAsync(Context c, string k, string t, TimeSpan e) => FailRenew ? Task.FromResult(false) : _l.RenewAsync(c, k, t, e);
    }

    // The lease outlasts a stall of the test machine, which would otherwise hand it to the other guard.
    private static ActiveGuard Guard(ILocker? l) => new(T.Config(c => { c.Locker = l; c.Logger = null; }), "election", TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task ActiveGuard_ElectsOneLeader_FailsOver_AndDemotesOnLostLease()
    {
        Assert.True(Guard(null).IsActive);
        Assert.Equal(TimeSpan.FromMilliseconds(100), new ActiveGuard(T.Config(), "c", TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1)).Interval);
        Assert.Equal(TimeSpan.FromMilliseconds(100), new ActiveGuard(T.Config(), "c", interval: TimeSpan.FromSeconds(1), ttl: TimeSpan.FromMilliseconds(300)).Interval);
        Assert.Equal(TimeSpan.FromMilliseconds(50), new ActiveGuard(T.Config(), "c", TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50)).Interval);
        var l = new Flaky();
        var (g1, g2) = (Guard(l), Guard(l));
        using var h1 = Bg.WithCancel();
        using var h2 = Bg.WithCancel();
        int p1 = 0, p2 = 0, d1 = 0;
        var r1 = g1.RunAsync(h1.Context, () => { Interlocked.Increment(ref p1); return Task.CompletedTask; }, () => Interlocked.Increment(ref d1));
        await T.Until(() => g1.IsActive);
        var r2 = g2.RunAsync(h2.Context, () => { Interlocked.Increment(ref p2); return Task.CompletedTask; }, null);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal((1, 0, true, false), (p1, p2, g1.IsActive, g2.IsActive));
        h1.Cancel();
        await r1;
        await T.Until(() => Volatile.Read(ref p2) > 0); // a guard is active before its callback runs, as in Go
        Assert.Equal((1, 1, 1, true), (p1, p2, d1, g2.IsActive));
        l.FailRenew = true;
        await T.Until(() => !g2.IsActive);
        l.FailRenew = false;
        h2.Cancel();
        await r2;
        // A leader that fails to activate gives up the lease.
        var demoted = 0;
        using var h3 = Bg.WithCancel();
        var bad = Guard(l).RunAsync(h3.Context, () => throw new RuleGoException("cannot start"), () => Interlocked.Increment(ref demoted));
        await T.Until(() => demoted > 0);
        using var h4 = Bg.WithCancel();
        var g5 = Guard(l);
        var ok = g5.RunAsync(h4.Context, () => Task.CompletedTask, null);
        await T.Until(() => g5.IsActive);
        h3.Cancel();
        h4.Cancel();
        await Task.WhenAll(bad, ok);
    }

    [Fact]
    public void ConfigUdfMetricsErrorsAndDsl()
    {
        var c = T.Config();
        c.RegisterUdf("f", "x");
        c.RegisterUdf("g", new Script(ScriptTypes.Js, "y"));
        Assert.Equal(("x", "y"), (c.GetUdf("f"), c.GetUdf("g", ScriptTypes.Js)));
        Assert.Equal("y", c.GetUdfs(ScriptTypes.Js)["g"]);
        var m = new EngineMetrics();
        m.IncrementCurrent(); m.IncrementTotal(); m.IncrementFailed(); m.IncrementSuccess(); m.DecrementCurrent();
        var snap = m.Get();
        m.Reset();
        Assert.Equal((0L, 1L, 1L, 1L, 0L), (snap.Current, snap.Total, snap.Failed, snap.Success, m.Total));
        var wrapped = Errors.Wrap("outer", Errors.NodeNotFound);
        Assert.Equal("outer: node not found", wrapped.Message);
        Assert.True(Errors.Is(wrapped, Errors.NodeNotFound) && !Errors.Is(wrapped, Errors.CacheMiss));
        var chain = GoJson.Deserialize<RuleChain>("""{"ruleChain":{"id":"c","additionalInfo":{"a":1}},"metadata":{"nodes":[{"id":"n1","type":"t","additionalInfo":{"x":"y"}}]}}""")!;
        Assert.Equal("n1", chain.GetNode("n1")!.Id);
        Assert.Null(chain.GetNode("n2"));
        Assert.Equal("y", chain.GetNode("n1")!.GetAdditionalInfo("x"));
        chain.Info.PutAdditionalInfo("b", 2);
        Assert.Equal(2, chain.Info.GetAdditionalInfo("b"));
        var forms = new ComponentFormList { ["a"] = new() { Type = "a", Category = "x" }, ["b"] = new() { Type = "b", Category = "x" }, ["c"] = new() { Type = "c", Category = "y" } };
        Assert.Equal(["a", "b"], forms.GetByPage(1, 2).Items.Select(f => f.Type));
        Assert.Equal((1, 3), (forms.GetByPage(2, 2).Items.Count, forms.GetByPage(2, 2).Total));
        Assert.ThrowsAny<RuleGoException>(() => forms.GetByPage(0, 2));
        using var sw = new StringWriter();
        var log = new StdLogger(sw) { Level = LogLevel.Warn };
        log.Info("no");
        log.Warn("yes");
        Assert.Equal("[WARN] yes", sw.ToString().Trim());
    }
}
