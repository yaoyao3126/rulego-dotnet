using RuleGo.Tests.Golden;
namespace RuleGo.Tests.Engine;

/// <summary>Ported from components/base: base_test.go, addressing_test.go, graceful_test.go.</summary>
public class BaseUnitTests
{
    private sealed class Conn(string addr) { public string Addr => addr; public bool Closed; }

    private sealed class ForeignShared(object? instance) : NodeBase, ISharedNode
    {
        public override string Type => "foreign";
        public override INode New() => new ForeignShared(instance);
        public override void Init(Config ruleConfig, Configuration configuration) { }
        public override ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => ValueTask.CompletedTask;
        public object? GetInstance() => instance;
    }

    private static IChainCtx Chain() => new RuleEngine(T.Id(), T.Chain("c", ["""{"id":"cm","type":"comment"}"""], []), Options.WithConfig(T.Config(c => c.Logger = null))).RootRuleChainCtx!;
    private static Configuration Bound(IChainCtx chain, string nodeId) => new() { [Keys.ChainCtx] = chain, [Keys.SelfDefinition] = new RuleNode { Id = nodeId } };

    private static SharedNode<Conn> Borrower(IChainCtx chain, string target, Config? config = null)
    {
        var s = new SharedNode<Conn>();
        s.Init(config ?? T.Config(), "t", "ref://" + target, false, () => throw new InvalidOperationException("borrowers never create"));
        s.BindChain(Bound(chain, "borrower"));
        return s;
    }

    private static SharedNode<Conn> Owner(IChainCtx? chain, string id, Func<Conn> create, bool now = false)
    {
        var s = new SharedNode<Conn>();
        s.Init(T.Config(), "t", "srv", now, create, c => c.Closed = true);
        if (chain is not null) s.BindChain(Bound(chain, id));
        return s;
    }

    [Fact]
    public async Task FailFast_IsSharedByConcurrentCallers()
    {
        var calls = 0;
        var s = Owner(null, "n", () => { Interlocked.Increment(ref calls); Thread.Sleep(20); throw new RuleGoException("dial: connection refused"); });
        s.InitFailRetryInterval = TimeSpan.FromSeconds(1);
        var errors = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Record.Exception(() => s.Get()))));
        Assert.All(errors, e => Assert.Contains("refused", e!.Message));
        Assert.Equal(1, calls);
        Assert.Equal(TimeSpan.FromSeconds(30), new SharedNode<Conn>().InitFailRetryInterval);
    }

    /// <summary>Go TestSharedNodeInitFailFast, InitFailClearedByClose and GetSafelyConcurrentSuccess.</summary>
    [Fact]
    public async Task FailWindow_RetryAfterWindow_CloseClears_ConcurrentSuccess()
    {
        var calls = 0;
        var fail = true;
        var s = Owner(null, "n", () => { Interlocked.Increment(ref calls); Thread.Sleep(20); return fail ? throw new RuleGoException("down") : new Conn("up"); });
        s.InitFailRetryInterval = TimeSpan.FromMilliseconds(300);
        Assert.ThrowsAny<RuleGoException>(() => s.Get());
        Assert.ThrowsAny<RuleGoException>(() => s.Get()); // inside the window: fails fast
        Assert.Equal(1, calls);
        await Task.Delay(350, TestContext.Current.CancellationToken);
        fail = false;
        Assert.Equal("up", s.Get().Addr); // retried after the window, failure cleared on success
        Assert.Equal(2, calls);

        // Close clears a failure record, so the next Get creates at once.
        fail = true;
        s.Close();
        s.InitFailRetryInterval = TimeSpan.FromHours(1);
        Assert.ThrowsAny<RuleGoException>(() => s.Get());
        fail = false;
        s.Close();
        Assert.Equal("up", s.Get().Addr);
        Assert.Equal(4, calls);

        // Concurrent first callers share one successful creation.
        calls = 0;
        var shared = Owner(null, "m", () => { Interlocked.Increment(ref calls); Thread.Sleep(50); return new Conn("one"); });
        var got = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => shared.Get())));
        Assert.Equal(1, calls);
        Assert.All(got, c => Assert.Same(got[0], c));
    }

    /// <summary>A client that opens when the test says so. Each open is recorded with its token.</summary>
    private sealed class Dialer
    {
        public readonly List<(TaskCompletionSource<Conn> Open, CancellationToken Dropped)> Dials = [];
        public Task<Conn> Dial(CancellationToken ct)
        {
            var open = new TaskCompletionSource<Conn>();
            Dials.Add((open, ct));
            return open.Task;
        }
        public SharedNode<Conn> Node(IChainCtx? chain = null, string id = "n")
        {
            var s = new SharedNode<Conn>();
            s.InitAsyncOpen(T.Config(c => c.Logger = null), "t", "srv", false, Dial, c => c.Closed = true);
            if (chain is not null) s.BindChain(Bound(chain, id));
            return s;
        }
    }

    private static async Task<string> Failure(Task<Conn> waiting) => (await Assert.ThrowsAnyAsync<RuleGoException>(() => waiting)).Message;

    [Fact]
    public async Task GetAsync_WaitersHoldNoThread_AndShareOneOpen()
    {
        var d = new Dialer();
        var s = d.Node();
        // All on this one thread: a call that blocked would never come back.
        var waiting = Enumerable.Range(0, 100).Select(_ => s.GetAsync().AsTask()).ToList();
        Assert.All(waiting, w => Assert.False(w.IsCompleted));
        Assert.False(s.Initialized);
        var c = new Conn("a");
        Assert.Single(d.Dials).Open.SetResult(c);
        foreach (var w in waiting) Assert.Same(c, await w);
        Assert.True(s.GetAsync().AsTask().IsCompletedSuccessfully);
        Assert.Equal(NodeStatus.Connected, s.ConnectionStatus().Status);

        // A failure reaches every waiter and starts the back-off.
        d = new();
        s = d.Node();
        waiting = [.. Enumerable.Range(0, 3).Select(_ => s.GetAsync().AsTask())];
        d.Dials[0].Open.SetException(new RuleGoException("refused"));
        foreach (var w in waiting) Assert.Equal("refused", await Failure(w));
        Assert.Equal("refused", await Failure(s.GetAsync().AsTask()));
        Assert.Single(d.Dials);
        Assert.Equal((NodeStatus.Reconnecting, "refused"), (s.ConnectionStatus().Status, s.ConnectionStatus().Message));
    }

    [Fact]
    public async Task GetAsync_BorrowersOfAnOpeningNodeHoldNoThread()
    {
        var chain = Chain();
        var d = new Dialer();
        chain.ResourceRegistry.Register("src", d.Node());
        var waiting = Enumerable.Range(0, 100).Select(_ => Borrower(chain, "src").GetAsync().AsTask()).ToList();
        Assert.All(waiting, w => Assert.False(w.IsCompleted));
        var c = new Conn("a");
        Assert.Single(d.Dials).Open.SetResult(c);
        foreach (var w in waiting) Assert.Same(c, await w);
    }

    [Fact]
    public async Task Close_WhileOpening_FailsWaitersAtOnce_AndClosesTheLateClient()
    {
        var chain = Chain();
        var d = new Dialer();
        var s = d.Node(chain);
        var waiting = s.GetAsync().AsTask();
        s.Close();
        Assert.Contains("closed while connecting", await Failure(waiting));
        Assert.True(d.Dials[0].Dropped.IsCancellationRequested);
        // The open succeeds all the same: nobody may get that client, and it must not leak.
        var late = new Conn("late");
        var again = s.GetAsync().AsTask();
        d.Dials[0].Open.SetResult(late);
        Assert.True(late.Closed);
        Assert.False(s.Initialized || again.IsCompleted || chain.Resources.TryLookup("n", out _));
        Assert.Equal(NodeStatus.Disconnected, s.ConnectionStatus().Status);
        var c = new Conn("second");
        d.Dials[1].Open.SetResult(c);
        Assert.Same(c, await again);
        Assert.True(chain.Resources.TryLookup("n", out _));

        // A late failure neither changes the status nor starts the back-off.
        d = new();
        s = d.Node();
        waiting = s.GetAsync().AsTask();
        s.Close();
        d.Dials[0].Open.SetException(new RuleGoException("cancelled"));
        Assert.Contains("closed while connecting", await Failure(waiting));
        Assert.Equal(NodeStatus.Disconnected, s.ConnectionStatus().Status);
        Assert.False(s.GetAsync().AsTask().IsCompleted);
        Assert.Equal(2, d.Dials.Count);
    }

    [Fact]
    public async Task Refresh_WhileOpening_GivesWaitersTheNewClient()
    {
        var d = new Dialer();
        var s = d.Node();
        var waiting = s.GetAsync().AsTask();
        var (fresh, late) = (new Conn("fresh"), new Conn("late"));
        s.Refresh(fresh);
        Assert.Same(fresh, await waiting);
        Assert.True(d.Dials[0].Dropped.IsCancellationRequested);
        d.Dials[0].Open.SetResult(late);
        Assert.Same(fresh, s.Get());
        Assert.True(late.Closed && !fresh.Closed);
    }

    [Fact]
    public async Task Reopen_SharesOneOpen_ReplacesOnlyTheDeadClient_AndSkipsTheBackOff()
    {
        var chain = Chain();
        var d = new Dialer();
        var s = d.Node(chain);
        var get = s.GetAsync().AsTask();
        var (first, second) = (new Conn("first"), new Conn("second"));
        d.Dials[0].Open.SetResult(first);
        await get;

        // A failed reopen keeps the dead client, so the next use tries again at once.
        s.MarkLost(first);
        var failing = s.ReopenAsync(first);
        d.Dials[1].Open.SetException(new RuleGoException("still down"));
        await Assert.ThrowsAnyAsync<RuleGoException>(() => failing);
        Assert.Same(first, s.Get());
        Assert.Equal((NodeStatus.Reconnecting, "connection lost"), (s.ConnectionStatus().Status, s.ConnectionStatus().Message));

        var reopening = Enumerable.Range(0, 100).Select(_ => s.ReopenAsync(first)).ToList();
        Assert.Equal(3, d.Dials.Count);
        d.Dials[2].Open.SetResult(second);
        foreach (var r in reopening) Assert.Same(second, await r);
        Assert.True(first.Closed && !second.Closed);
        Assert.Same(second, ((ConnHolder<Conn>)(chain.Resources.TryLookup("n", out var h) ? h : null)!).Value);

        // Reports about the first client that come late leave its replacement alone.
        Assert.Same(second, await s.ReopenAsync(first));
        s.MarkLost(first);
        Assert.False(s.Discard(first));
        Assert.Equal((3, NodeStatus.Connected), (d.Dials.Count, s.ConnectionStatus().Status));
        Assert.True(s.Discard(second));
        Assert.True(second.Closed && !s.Initialized);
        Assert.Equal(NodeStatus.Disconnected, s.ConnectionStatus().Status);

        // After a failed first open, reopening does not wait for the back-off.
        d = new();
        s = d.Node();
        get = s.GetAsync().AsTask();
        d.Dials[0].Open.SetException(new RuleGoException("down"));
        await Failure(get);
        var now = s.ReopenAsync(null);
        d.Dials[1].Open.SetResult(second);
        Assert.Same(second, await now);
    }

    /// <summary>Go TestSharedNodeConnectionStatusDelegation and TestConnHolderStatus.</summary>
    [Fact]
    public void BorrowerStatus_HolderThenPoolThenLocal()
    {
        var holder = new ConnHolder<Conn> { Value = new("a") };
        holder.SetStatus(new(NodeStatus.Connected));
        holder.Value = new("b"); // the status snapshot is independent of the held connection
        Assert.Equal(NodeStatus.Connected, holder.ConnectionStatus().Status);

        var chain = Chain();
        chain.ResourceRegistry.Register("h", holder);
        Assert.Equal(NodeStatus.Connected, Borrower(chain, "h").ConnectionStatus().Status); // 1. chain holder

        var config = T.Config(x => x.Logger = null);
        var pool = new NodePool(config);
        config.NodePool = pool;
        var db = Path.Combine(Directory.CreateTempSubdirectory("rulego-status").FullName, "p.db");
        pool.NewFromRuleNode(new RuleNode { Id = "p", Type = "dbClient", Configuration = new() { ["driverName"] = "sqlite3", ["dsn"] = db, ["sql"] = "select 1" } });
        var source = (IConnectionStatus)pool.Get("p")!.GetNode()!;
        pool.Get("p")!.GetInstance();
        Assert.Equal(NodeStatus.Connected, source.ConnectionStatus().Status);
        var borrower = Borrower(chain, "p", config);
        Assert.Equal(source.ConnectionStatus(), borrower.ConnectionStatus()); // 2. pool source node
        pool.Stop();

        Assert.Equal(NodeStatus.None, Borrower(chain, "absent").ConnectionStatus().Status); // 3. own snapshot
    }

    [Fact]
    public async Task SetStatus_FromInsideCreate_DoesNotDeadlock()
    {
        SharedNode<Conn> s = null!;
        s = Owner(null, "n", () => { s.SetStatus(NodeStatus.Reconnecting, "dialing"); return new("c"); });
        var got = Task.Run(() => s.Get(), TestContext.Current.CancellationToken);
        Assert.Same(got, await Task.WhenAny(got, Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)));
        Assert.Equal(NodeStatus.Connected, s.ConnectionStatus().Status);
    }

    [Fact]
    public void Status_StrictSoftAndManual()
    {
        Assert.Equal(NodeStatus.Connected, Owner(null, "n", () => new("c"), now: true).ConnectionStatus().Status);
        var strict = new SharedNode<Conn>();
        Assert.Contains("refused", Assert.ThrowsAny<RuleGoException>(() => strict.Init(T.Config(), "t", "srv", true, () => throw new RuleGoException("connection refused"))).Message);
        Assert.Equal(NodeStatus.Reconnecting, strict.ConnectionStatus().Status);
        var soft = new SharedNode<Conn>();
        soft.Init(T.Config(), "t", "srv", true, () => throw new RuleGoException("connection refused"), softFail: true);
        Assert.Equal((NodeStatus.Reconnecting, "connection refused"), (soft.ConnectionStatus().Status, soft.ConnectionStatus().Message));
        soft.SetStatus(NodeStatus.Disconnected, "graceful stop");
        Assert.Equal((NodeStatus.Disconnected, "graceful stop"), (soft.ConnectionStatus().Status, soft.ConnectionStatus().Message));

        // Go TestConnStatusTransitions / TestConnStatusConcurrent: status and message change together and read back as a pair.
        var c = new SharedNode<Conn>();
        Assert.Equal(NodeStatus.None, c.ConnectionStatus().Status);
        foreach (var (st, m) in (ValueTuple<NodeStatus, string>[])[(NodeStatus.Connected, ""), (NodeStatus.Reconnecting, "connection lost"), (NodeStatus.Disconnected, "")])
        {
            c.SetStatus(st, m);
            Assert.Equal((st, m), (c.ConnectionStatus().Status, c.ConnectionStatus().Message));
        }
        var pairs = new Dictionary<NodeStatus, string> { [NodeStatus.Connected] = "up", [NodeStatus.Reconnecting] = "retrying", [NodeStatus.Disconnected] = "down" };
        c.SetStatus(NodeStatus.Connected, "up"); // start from a consistent pair
        var torn = 0;
        Parallel.For(0, 4000, i =>
        {
            if (i % 2 == 0) { var st = pairs.Keys.ElementAt(i % 3); c.SetStatus(st, pairs[st]); }
            else if (c.ConnectionStatus() is var info && pairs.TryGetValue(info.Status, out var want) && want != info.Message) Interlocked.Increment(ref torn);
        });
        Assert.Equal(0, torn);
    }

    [Fact]
    public void Accessors_NotInit_PoolFallback()
    {
        var empty = new SharedNode<Conn>();
        Assert.False(empty.IsInit || empty.IsFromPool || empty.Initialized || empty.IsBorrower);
        Assert.Equal("", empty.RefTarget);
        Assert.Same(NodeUtils.ClientNotInit, Record.Exception(() => empty.Get()));
        var lazy = Owner(null, "n", () => new("client"));
        Assert.True(lazy.IsInit && !lazy.Initialized);
        Assert.Equal("client", lazy.Get().Addr);
        Assert.True(lazy.Initialized);
        lazy.Close();

        var noPool = new SharedNode<Conn>();
        noPool.Init(T.Config(), "t", "ref://pool1", true, () => new("x"));
        Assert.True(noPool.IsFromPool && noPool.IsBorrower);
        Assert.Equal("pool1", noPool.RefTarget);
        Assert.Same(NodeUtils.NodePoolNil, Record.Exception(() => noPool.Get()));
        var config = T.Config(c => c.Logger = null);
        var pool = new NodePool(config);
        config.NodePool = pool;
        var fromPool = new SharedNode<Conn>();
        fromPool.Init(config, "t", "ref://missing", false, () => new("x"));
        Assert.Contains("not found", Assert.ThrowsAny<RuleGoException>(() => fromPool.Get()).Message);
    }

    [Fact]
    public void Refresh_AfterFailure_And_Close()
    {
        var calls = 0;
        var s = Owner(null, "n", () => { calls++; throw new RuleGoException("down"); });
        s.InitFailRetryInterval = TimeSpan.FromHours(1);
        Assert.ThrowsAny<RuleGoException>(() => s.Get());
        var fresh = new Conn("fresh");
        s.Refresh(fresh);
        Assert.Same(fresh, s.Get());
        Assert.Equal((1, NodeStatus.Connected), (calls, s.ConnectionStatus().Status));
        s.Close();
        Assert.True(fresh.Closed);
        Assert.Equal(NodeStatus.Disconnected, s.ConnectionStatus().Status);
        s.Close(); // closing twice is harmless
        var disposable = new SharedNode<MemoryStream>();
        var ms = new MemoryStream();
        disposable.Init(T.Config(), "t", "srv", true, () => ms);
        disposable.Close();
        Assert.False(ms.CanRead); // without a close action the client is disposed
    }

    [Fact]
    public void Chain_RegisterBackfillUnregisterAndForeignEntries()
    {
        var chain = Chain();
        var eager = new SharedNode<Conn>();
        eager.Init(T.Config(), "t", "srv", true, () => new("c"));
        Assert.False(chain.Resources.TryLookup("n1", out _));
        eager.BindChain(Bound(chain, "n1"));
        Assert.True(chain.Resources.TryLookup("n1", out var holder));
        Assert.Equal("c", ((ConnHolder<Conn>)holder!).Value!.Addr);
        eager.Close();
        Assert.False(chain.Resources.TryLookup("n1", out _));

        var src = Owner(chain, "n2", () => new("c2"));
        src.Get();
        var foreign = new object();
        chain.ResourceRegistry.Register("n2", foreign);
        src.Close();
        Assert.True(chain.Resources.TryLookup("n2", out var still) && ReferenceEquals(still, foreign));

        var unbound = Owner(null, "n3", () => new("c3"));
        unbound.BindChain([]); // no chain in the configuration
        Assert.Equal("c3", unbound.Get().Addr);
    }

    [Fact]
    public void Borrow_FromHolderEndpointLazyNodeAndErrors()
    {
        var chain = Chain();
        var src = Owner(chain, "src", () => new("lazy"));
        src.Get();
        Assert.Equal("lazy", Borrower(chain, "src").Get().Addr); // registered once the owner connects
        var fresh = new Conn("new");
        src.Refresh(fresh);
        Assert.Same(fresh, Borrower(chain, "src").Get());

        chain.ResourceRegistry.Register("nil", new ConnHolder<Conn>());
        Assert.Contains("connection is nil", Assert.ThrowsAny<RuleGoException>(() => Borrower(chain, "nil").Get()).Message);
        chain.ResourceRegistry.Register("wrong", "a string");
        Assert.Contains("incompatible", Assert.ThrowsAny<RuleGoException>(() => Borrower(chain, "wrong").Get()).Message);
        chain.ResourceRegistry.Register("other", new ConnHolder<string> { Value = "x" });
        Assert.Contains("incompatible", Assert.ThrowsAny<RuleGoException>(() => Borrower(chain, "other").Get()).Message);
        // An entry that is an ISharedNode but not a SharedNode resolves through GetInstance.
        var foreignConn = new Conn("foreign");
        chain.ResourceRegistry.Register("fs", new ForeignShared(foreignConn));
        Assert.Same(foreignConn, Borrower(chain, "fs").Get());
        chain.ResourceRegistry.Register("fsnull", new ForeignShared(null));
        Assert.Contains("connection is nil", Assert.ThrowsAny<RuleGoException>(() => Borrower(chain, "fsnull").Get()).Message);
        var self = Borrower(chain, "self");
        chain.ResourceRegistry.Register("self", self);
        Assert.Contains("circular ref://", Assert.ThrowsAny<RuleGoException>(() => self.Get()).Message);
        Assert.Same(NodeUtils.NodePoolNil, Record.Exception(() => Borrower(chain, "absent").Get()));
        Assert.Equal(NodeStatus.None, Borrower(chain, "absent").ConnectionStatus().Status);
        var holder = new ConnHolder<Conn> { Value = new("h") };
        holder.SetStatus(new(NodeStatus.Reconnecting, "flaky"));
        chain.ResourceRegistry.Register("h", holder);
        Assert.Equal((NodeStatus.Reconnecting, "flaky"), (Borrower(chain, "h").ConnectionStatus().Status, Borrower(chain, "h").ConnectionStatus().Message));
    }

    private sealed class StubPool(Dictionary<string, object> items) : INodePool
    {
        public bool TryLookup(string id, out object? resource) { var ok = items.TryGetValue(id, out var r); resource = r; return ok; }
        public INodePool Load(string dsl) => throw new NotSupportedException();
        public INodePool LoadFromRuleChain(RuleChain def) => throw new NotSupportedException();
        public ISharedNodeCtx NewFromEndpoint(EndpointDsl def) => throw new NotSupportedException();
        public ISharedNodeCtx NewFromRuleNode(RuleNode def) => throw new NotSupportedException();
        public ISharedNodeCtx AddNode(INode node) => throw new NotSupportedException();
        public ISharedNodeCtx? Get(string id) => null;
        public object? GetInstance(string id) => null;
        public void Del(string id) { }
        public void Stop() { }
        public IReadOnlyList<ISharedNodeCtx> GetAll() => [];
        public Dictionary<string, List<RuleNode>> GetAllDef() => [];
    }

    private sealed class FakeSender(Exception? fail = null) : ITargetSender
    {
        public string Target = "", Data = "";
        public (int Sent, int Failed) SendToTarget(string target, byte[] data)
        {
            (Target, Data) = (target, Encoding.UTF8.GetString(data));
            return fail is null ? (2, 1) : throw fail;
        }
    }

    /// <summary>Go TestTargetResolver_MetadataExpression (flat key), TestResolveResourcePoolFallback, TestResolveResourceFromCtx,
    /// TestLoadConnFromCtx, TestSendToRefTarget and TestSendToRefTargetPoolResolution.</summary>
    [Fact]
    public void Addressing_CtxChainOrPool_SendCountsAndErrors()
    {
        var chain = Chain();
        chain.ResourceRegistry.Register("k", "chain-v");
        var c = new Conn("a");
        chain.ResourceRegistry.Register("h", new ConnHolder<Conn> { Value = c });
        var poolConn = new Conn("p");
        var pool = new StubPool(new() { ["k"] = "pool-v", ["p"] = "pool-p", ["ph"] = new ConnHolder<Conn> { Value = poolConn } });
        var inChain = new MockRuleContext(T.Config(), null) { Chain = chain };
        var noChain = new MockRuleContext(T.Config(), null);
        Assert.Equal(("chain-v", "pool-p"), (Addressing.Resolve(inChain, pool, "k"), Addressing.Resolve(inChain, pool, "p")));
        Assert.Equal("pool-v", Addressing.Resolve(noChain, pool, "k")); // without a chain only the pool is searched
        Assert.Null(Addressing.Resolve(noChain, null, "k"));
        Assert.Null(Addressing.Resolve(chain.Resources, pool, "nope"));
        Assert.Same(c, Addressing.LoadConn<Conn>(chain.Resources, pool, "h"));
        Assert.Same(poolConn, Addressing.LoadConn<Conn>(chain.Resources, pool, "ph"));
        Assert.Null(Addressing.LoadConn<Conn>(chain.Resources, pool, "k")); // not a holder

        var sender = new FakeSender();
        chain.ResourceRegistry.Register("dev", sender);
        Assert.Equal((2, 1), Addressing.SendToRefTarget(inChain, pool, "dev", "DEV_1", "hello"u8.ToArray()));
        Assert.Equal(("DEV_1", "hello"), (sender.Target, sender.Data));
        var reset = new IOException("peer reset");
        chain.ResourceRegistry.Register("bad", new FakeSender(reset));
        Assert.Same(reset, Record.Exception(() => Addressing.SendToRefTarget(inChain, pool, "bad", "*", [])));
        var pooled = new FakeSender();
        Assert.Equal((2, 1), Addressing.SendToRefTarget(noChain, new StubPool(new() { ["ps"] = pooled }), "ps", "*", "x"u8.ToArray()));

        // ${host} resolves from the flattened metadata as well as ${metadata.host}.
        var msg = T.Msg("M", "{}", T.Md(("host", "10.0.0.1")));
        Assert.Equal(("10.0.0.1", "10.0.0.1"), (new TargetResolver("${host}").Resolve(noChain, msg), new TargetResolver("${metadata.host}").Resolve(noChain, msg)));
        Assert.Equal(("192.168.1.100", "192.168.1.100"), (new TargetResolver("192.168.1.100").Literal, new TargetResolver("192.168.1.100").Resolve(noChain, msg)));
    }

    [Fact]
    public void Addressing_ResolveAndLoadConn()
    {
        var chain = Chain();
        chain.ResourceRegistry.Register("k", "v");
        Assert.Equal("v", Addressing.Resolve(chain.Resources, null, "k"));
        Assert.Null(Addressing.Resolve(chain.Resources, null, "missing"));
        Assert.Null(Addressing.Resolve((IResourceLookup?)null, null, "k"));
        var c = new Conn("a");
        chain.ResourceRegistry.Register("h", new ConnHolder<Conn> { Value = c });
        chain.ResourceRegistry.Register("empty", new ConnHolder<Conn>());
        Assert.Same(c, Addressing.LoadConn<Conn>(chain.Resources, null, "h"));
        Assert.Null(Addressing.LoadConn<Conn>(chain.Resources, null, "k"));
        Assert.Null(Addressing.LoadConn<Conn>(chain.Resources, null, "missing"));
        Assert.Null(Addressing.LoadConn<Conn>(chain.Resources, null, "empty"));
        var config = T.Config(x => x.Logger = null);
        var pool = new NodePool(config);
        config.NodePool = pool;
        var db = Path.Combine(Directory.CreateTempSubdirectory("rulego-addr").FullName, "p.db");
        pool.NewFromRuleNode(new RuleNode { Id = "p", Type = "dbClient", Configuration = new() { ["driverName"] = "sqlite3", ["dsn"] = db, ["sql"] = "select 1" } });
        Assert.NotNull(Addressing.Resolve(chain.Resources, pool, "p")); // falls back to the node pool
        var ctx = new MockRuleContext(T.Config(), null) { Chain = chain };
        Assert.True(Errors.Is(Record.Exception(() => Addressing.SendToRefTarget(ctx, pool, "nope", "", [])), Addressing.ResourceNotFound));
        Assert.True(Errors.Is(Record.Exception(() => Addressing.SendToRefTarget(ctx, pool, "k", "", [])), Addressing.NotTargetSender));
        pool.Stop();
    }

    [Fact]
    public void NodeUtils_All()
    {
        var vars = new Dict { ["a"] = "1" };
        Assert.Same(vars, NodeUtils.GetVars(new() { [Keys.Vars] = vars })![Keys.Vars]);
        Assert.Null(NodeUtils.GetVars([]));
        var chain = Chain();
        var rn = new RuleNode { Id = "n" };
        Assert.Same(chain, NodeUtils.GetChainCtx(new() { [Keys.ChainCtx] = chain }));
        Assert.Same(rn, NodeUtils.GetSelfDefinition(new() { [Keys.SelfDefinition] = rn }));
        Assert.Null(NodeUtils.GetChainCtx(new() { [Keys.ChainCtx] = "wrong" }));
        Assert.Equal("", NodeUtils.GetSelfDefinition(new() { [Keys.SelfDefinition] = "wrong" }).Id);
        Assert.True(NodeUtils.IsInitNetResource(new() { [Keys.IsInitNetResource] = true }));
        Assert.False(NodeUtils.IsInitNetResource([]));
        var ctx = new MockRuleContext(T.Config(), null);
        var msg = T.Msg("T", "{}", T.Md(("k", "v")));
        Assert.False(NodeUtils.GetEnv(ctx, msg).ContainsKey("k"));
        Assert.Equal("v", NodeUtils.GetEnvAndMetadata(ctx, msg)["k"]);
        Assert.Equal(1.0, ((Dict)NodeUtils.GetDataByType(T.Msg("T", """{"a":1}"""))!)["a"]);
        Assert.Equal("{bad", NodeUtils.GetDataByType(T.Msg("T", "{bad")));
        Assert.Equal("hello", NodeUtils.GetDataByType(T.Msg("T", "hello", dataType: DataTypes.Text)));
        var bin = RuleMsg.FromBytes(0, "T", DataTypes.Binary, null, [1, 2, 3]);
        Assert.Equal([1, 2, 3], (byte[])NodeUtils.GetDataByType(bin)!);
        var c = new Configuration { ["host"] = " 127.0.0.1 ", ["port"] = 8080, ["empty"] = "  " };
        NodeUtils.TrimStrings(c);
        Assert.Equal(("127.0.0.1", 8080, ""), (c["host"], c["port"], c["empty"]));
    }

    /// <summary>Go hands scripts a private copy of the payload; .NET's JS bridge copies on conversion, so fork branches stay independent.</summary>
    [Fact]
    public async Task ScriptMutationsDoNotLeakAcrossBranches()
    {
        var e = T.New(T.Id(), T.Chain("leak", ["""{"id":"f","type":"fork"}""",
            T.Js("a", "msg.items.push(9); msg.k='a'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"),
            T.Js("b", "return {'msg':msg,'metadata':metadata,'msgType':msgType};"),
            """{"id":"bin","type":"jsTransform","configuration":{"jsScript":"msg[0]=7; return {'msg':String(msg[0]),'metadata':metadata,'msgType':msgType};"}}"""],
            T.Success(("f", "a"), ("f", "b"), ("f", "bin"))));
        var outs = new ConcurrentDictionary<string, string>();
        await e.OnMsgAndWaitAsync(T.Msg("M", """{"items":[1]}"""), Options.OnEnd((c, m, _, _) => outs[c!.GetSelfId()] = m.GetData()));
        Assert.Equal("""{"items":[1]}""", outs["b"]);
        Assert.Contains("9", outs["a"]);
        var bin = RuleMsg.FromBytes(0, "M", DataTypes.Binary, null, [1, 2]);
        await e.OnMsgAndWaitAsync(bin, Options.StartNode("bin"));
        Assert.Equal([1, 2], bin.GetBytes());
        T.Del(e.Id);
    }

    // ---- graceful shutdown ----
    /// <summary>Go TestGracefulShutdownDefaultTimeout/_CustomTimeout/_WithTimeout, TestCheckShutdownContext,
    /// TestGracefulShutdownConcurrentOperations, _IntegrationWithComponents and _WithSimulatedWork.</summary>
    [Fact]
    public async Task Graceful_ConfiguredTimeout_CheckContext_WorkersDrain()
    {
        Assert.Equal(GracefulShutdown.DefaultShutdownTimeout, new GracefulShutdown().ShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), GracefulShutdown.DefaultShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), new GracefulShutdown(TimeSpan.FromSeconds(10)).ShutdownTimeout);

        // The configured timeout bounds the wait for work that never finishes.
        var stuck = new GracefulShutdown(TimeSpan.FromMilliseconds(100));
        stuck.Increment();
        var stops = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await stuck.GracefulStopAsync(() => Interlocked.Increment(ref stops));
        Assert.InRange(sw.ElapsedMilliseconds, 95, 1000);
        Assert.Equal(1, stops);

        GracefulShutdown.CheckShutdownContext(null);
        GracefulShutdown.CheckShutdownContext(Context.Background);
        var cancelled = Context.Background.WithCancel();
        cancelled.Cancel();
        Assert.Contains("operation cancelled", Assert.ThrowsAny<RuleGoException>(() => GracefulShutdown.CheckShutdownContext(cancelled.Context)).Message);
        using var timed = Context.Background.WithTimeout(TimeSpan.FromMilliseconds(10));
        await T.Until(() => timed.Context.IsDone);
        Assert.Contains("operation cancelled", Assert.ThrowsAny<RuleGoException>(() => GracefulShutdown.CheckShutdownContext(timed.Context)).Message);

        // 100 concurrent checks around a stop: each sees either running or shutting down, the stop runs once.
        var g = new GracefulShutdown(TimeSpan.FromSeconds(5));
        long ok = 0, refused = 0;
        var checks = Enumerable.Range(0, 100).Select(i => Task.Run(async () =>
        {
            if (i == 50) await g.GracefulStopAsync(() => Interlocked.Increment(ref stops));
            try { g.CheckShutdownSignal(); Interlocked.Increment(ref ok); } catch (RuleGoException) { Interlocked.Increment(ref refused); }
        }));
        await Task.WhenAll(checks);
        Assert.Equal(100, ok + refused);
        Assert.Equal(2, stops);
        Assert.True(g.IsShuttingDown);

        // Workers stop taking new steps once shutdown starts, finish their current one, and the stop waits for them.
        var w = new GracefulShutdown(TimeSpan.FromSeconds(5));
        long running = 0, finished = 0, sawShutdown = 0;
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            w.Increment();
            Interlocked.Increment(ref running);
            try
            {
                while (true)
                {
                    try { w.CheckShutdownSignal(); } catch (RuleGoException) { Interlocked.Increment(ref sawShutdown); break; }
                    await Task.Delay(5);
                }
            }
            finally { Interlocked.Decrement(ref running); Interlocked.Increment(ref finished); w.Decrement(); }
        })).ToArray();
        await T.Until(() => Interlocked.Read(ref running) == 8);
        sw.Restart();
        await w.GracefulStopAsync(null);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        await Task.WhenAll(workers);
        Assert.Equal((0L, 8L, 8L, 0L), (running, finished, sawShutdown, w.ActiveOperations));
        Assert.True(w.ShutdownContext.IsDone);
    }

    [Fact]
    public async Task Graceful_TwoPhaseStop()
    {
        var g = new GracefulShutdown();
        Assert.False(g.IsShuttingDown);
        Assert.False(g.ShutdownContext.IsDone);
        g.CheckShutdownSignal();
        var stops = 0;
        g.Increment();
        var stop = g.GracefulStopAsync(() => Interlocked.Increment(ref stops), TimeSpan.FromSeconds(5));
        await T.Until(() => g.IsShuttingDown);
        Assert.False(g.ShutdownContext.IsDone); // phase 1 waits for active work
        Assert.Contains("operation cancelled due to shutdown", Assert.ThrowsAny<RuleGoException>(g.CheckShutdownSignal).Message);
        g.Decrement();
        await stop;
        Assert.True(g.ShutdownContext.IsDone);
        Assert.Equal(1, stops);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => g.GracefulStopAsync(() => Interlocked.Increment(ref stops), TimeSpan.FromSeconds(1))));
        Assert.Equal(1, stops); // only the first call stops

        var slow = new GracefulShutdown();
        slow.Increment();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await slow.GracefulStopAsync(null, TimeSpan.FromMilliseconds(150));
        Assert.InRange(sw.ElapsedMilliseconds, 140, 1000);
        Assert.True(slow.ShutdownContext.IsDone);

        // Go TestGracefulShutdownLogging / WithNilLogger: a stop callback that outlasts the timeout still completes,
        // runs exactly once, and leaves the instance shut down.
        var blocking = new GracefulShutdown();
        var called = false;
        await blocking.GracefulStopAsync(() => { Thread.Sleep(200); called = true; }, TimeSpan.FromMilliseconds(100));
        Assert.True(called);
        Assert.True(blocking.IsShuttingDown);
    }

    [Fact]
    public async Task Graceful_CountersWaitsAndReloading()
    {
        var g = new GracefulShutdown();
        Assert.Equal((1L, 2L, 2L, 1L, 0L), (g.Increment(), g.Increment(), g.ActiveOperations, g.Decrement(), g.Decrement()));
        g.Increment();
        _ = Task.Delay(100, TestContext.Current.CancellationToken).ContinueWith(_ => g.Decrement());
        Assert.True(await g.WaitForActiveOperationsAsync(TimeSpan.FromSeconds(2)));
        g.Increment();
        Assert.False(await g.WaitForActiveOperationsAsync(TimeSpan.FromMilliseconds(50)));
        Assert.False(g.IsReloading);
        g.IsReloading = true;
        Assert.False(await g.WaitForReloadCompleteAsync(TimeSpan.FromMilliseconds(5)));
        _ = Task.Delay(50, TestContext.Current.CancellationToken).ContinueWith(_ => g.IsReloading = false);
        Assert.True(await g.WaitForReloadCompleteAsync(TimeSpan.FromSeconds(2)));
        var forced = new GracefulShutdown();
        forced.ForceStop(); // the signal alone, without entering shutdown, still stops work
        Assert.False(forced.IsShuttingDown);
        Assert.Contains("operation cancelled", Assert.ThrowsAny<RuleGoException>(forced.CheckShutdownSignal).Message);
    }

    /// <summary>What Go's ContextUtils helpers check: cancellation, deadline, and which error a context reports.</summary>
    [Fact]
    public async Task Context_CancellationDeadlineAndErrors()
    {
        Assert.False(Context.Background.IsDone);
        Assert.Null(Context.Background.Err);
        using var c = Context.Background.WithCancel();
        Assert.Null(c.Context.Err);
        c.Cancel();
        Assert.True(c.Context.IsDone);
        Assert.Same(Errors.ContextCanceled, c.Context.Err);
        using var t = Context.Background.WithTimeout(TimeSpan.FromMilliseconds(30));
        await Task.Delay(80, TestContext.Current.CancellationToken);
        Assert.Same(Errors.ContextDeadlineExceeded, t.Context.Err);
        using var parent = Context.Background.WithCancel();
        var child = parent.Context.WithValue("k", "v").WithTimeout(TimeSpan.FromMinutes(1));
        parent.Cancel();
        Assert.True(child.Context.IsDone);
        Assert.Equal("v", child.Context.Value("k"));
        using var expired = Context.Background.WithDeadline(DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Same(Errors.ContextDeadlineExceeded, expired.Context.Err);
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() =>
        {
            using var h = Context.Background.WithCancel();
            if (i % 2 == 0) h.Cancel();
            Assert.Equal(i % 2 == 0, h.Context.IsDone);
        })));
    }
}
