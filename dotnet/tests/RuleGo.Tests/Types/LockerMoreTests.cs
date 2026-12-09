namespace RuleGo.Tests.Types;

/// <summary>The rest of api/types/locker_test.go and active_guard_test.go.</summary>
public class LockerMoreTests
{
    private static readonly Context Bg = Context.Background;

    private class Renewless(LocalLocker l) : ILocker
    {
        public Task<string> LockAsync(Context c, string k, TimeSpan e) => l.LockAsync(c, k, e);
        public virtual Task UnlockAsync(Context c, string k, string t) => l.UnlockAsync(c, k, t);
        public Task<string?> TryLockAsync(Context c, string k, TimeSpan e) => l.TryLockAsync(c, k, e);
        public Task<string> LockWithRetryAsync(Context c, string k, TimeSpan e, TimeSpan i, int n) => l.LockWithRetryAsync(c, k, e, i, n);
    }

    private sealed class UnlockFails(LocalLocker l) : Renewless(l)
    {
        public override Task UnlockAsync(Context c, string k, string t) => Task.FromException(new RuleGoException("unlock backend down"));
    }

    private sealed class Counting : ILogger { public int Warn; public void Log(LogLevel level, string message) { if (level == LogLevel.Warn) Interlocked.Increment(ref Warn); } }

    private static ActiveGuard Guard(ILocker l, ILogger? log = null, int ttl = 200, string scope = "election") =>
        new(T.Config(c => { c.Locker = l; c.Logger = log; }), scope, TimeSpan.FromMilliseconds(ttl), TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task LocalLocker_Renew()
    {
        var l = new LocalLocker();
        var token = (await l.TryLockAsync(Bg, "k", TimeSpan.FromMilliseconds(50)))!;
        Assert.True(await l.RenewAsync(Bg, "k", token, TimeSpan.FromMilliseconds(200)));
        await Task.Delay(60, TestContext.Current.CancellationToken);
        Assert.Null(await l.TryLockAsync(Bg, "k", TimeSpan.FromMilliseconds(50)));
        Assert.False(await l.RenewAsync(Bg, "k", "wrong-token", TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task ActiveGuard_RenewsByRelockingWhenLockerCannotRenew()
    {
        var g = Guard(new Renewless(new LocalLocker()));
        using var h = Bg.WithCancel();
        var demoted = 0;
        var run = g.RunAsync(h.Context, () => Task.CompletedTask, () => Interlocked.Increment(ref demoted));
        await T.Until(() => g.IsActive);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.True(g.IsActive);
        Assert.Equal(0, demoted);
        h.Cancel();
        await run;
    }

    [Fact]
    public async Task ActiveGuard_UnlockFailureDuringRenewDemotes()
    {
        var log = new Counting();
        var g = Guard(new UnlockFails(new LocalLocker()), log);
        using var h = Bg.WithCancel();
        var demoted = 0;
        var run = g.RunAsync(h.Context, () => Task.CompletedTask, () => Interlocked.Increment(ref demoted));
        await T.Until(() => demoted > 0);
        Assert.False(g.IsActive);
        Assert.True(log.Warn > 0);
        h.Cancel();
        await run;
    }

    [Fact]
    public async Task ActiveGuard_Demote()
    {
        var l = new LocalLocker();
        var g1 = Guard(l, ttl: 1000, scope: "demote");
        using var h1 = Bg.WithCancel();
        var r1 = g1.RunAsync(h1.Context, () => Task.CompletedTask, null);
        await T.Until(() => g1.IsActive);
        var demoted = 0;
        await g1.DemoteAsync(() => demoted++);
        Assert.Equal((1, false), (demoted, g1.IsActive));
        await g1.DemoteAsync(() => throw new InvalidOperationException("must not fire when standby"));
        var g2 = Guard(l, ttl: 1000, scope: "demote");
        using var h2 = Bg.WithCancel();
        var r2 = g2.RunAsync(h2.Context, () => Task.CompletedTask, null);
        await T.Until(() => g2.IsActive, 2000);
        await new ActiveGuard(T.Config(), "s").DemoteAsync(null);
        h1.Cancel();
        h2.Cancel();
        await Task.WhenAll(r1, r2);
    }

    [Fact]
    public async Task LocalLocker_SweepsExpiredEntries()
    {
        var old = LocalLocker.SweepInterval;
        LocalLocker.SweepInterval = TimeSpan.FromMilliseconds(20);
        try
        {
            var l = new LocalLocker();
            for (var i = 0; i < 100; i++) await l.TryLockAsync(Bg, $"k{i}", TimeSpan.FromMilliseconds(30));
            Assert.Equal(100, l.Count);
            await Task.Delay(60, TestContext.Current.CancellationToken);
            Assert.NotNull(await l.TryLockAsync(Bg, "trigger", TimeSpan.FromMinutes(1)));
            Assert.Equal(1, l.Count);
        }
        finally { LocalLocker.SweepInterval = old; }
    }

    [Fact]
    public async Task LocalLocker_SingleAttemptDoesNotSleep()
    {
        var l = new LocalLocker();
        await l.LockWithRetryAsync(Bg, "free", TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(1), 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<RuleGoException>(() => l.LockWithRetryAsync(Bg, "free", TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(50), 0));
        Assert.True(sw.ElapsedMilliseconds < 30);
    }

    private sealed class TtlLocker : ILocker
    {
        public TimeSpan Ttl;
        public Task<string> LockAsync(Context c, string k, TimeSpan e) => throw new NotSupportedException();
        public Task UnlockAsync(Context c, string k, string t) => Task.CompletedTask;
        public Task<string?> TryLockAsync(Context c, string k, TimeSpan e) { Ttl = e; return Task.FromResult<string?>("t"); }
        public Task<string> LockWithRetryAsync(Context c, string k, TimeSpan e, TimeSpan i, int n) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OnceGuard_TtlAndScope()
    {
        var l = new TtlLocker();
        Assert.True(await new OnceGuard(T.Config(c => c.Locker = l), "schedule:o1:ep1:r1", TimeSpan.FromMinutes(5)).AllowAsync(Bg, "1000"));
        Assert.Equal(TimeSpan.FromMinutes(5), l.Ttl);
        Assert.Equal("schedule:tenantA:chain1:r1", OnceGuard.Scope("schedule", "tenantA", "chain1", "r1"));
        Assert.Equal("schedule:r1", OnceGuard.Scope("schedule", "", "", "r1"));
        Assert.Equal("mqtt:tenantB", OnceGuard.Scope("mqtt", "tenantB"));
    }
}
