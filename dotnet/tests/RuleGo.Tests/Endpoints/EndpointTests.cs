using System.Net;
using System.Net.Http.Json;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
using RuleGo.Endpoints.Schedule;
namespace RuleGo.Tests.Endpoints;

public class RestEndpointTests
{
    private static int _port = 18600;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private static int Port() => Interlocked.Increment(ref _port);

    private static RestEndpoint New(int port, Action<Configuration>? f = null)
    {
        var c = new Configuration { ["server"] = $"127.0.0.1:{port}" };
        f?.Invoke(c);
        return (RestEndpoint)EndpointRegistry.Default.New(RestEndpoint.TypeName, T.Config(), c);
    }

    private static Router Echo(string path, string chain) => new Router().From(path).To("chain:" + chain).Process(Processors.Out.Get("responseToBody")!).Wait().End();

    [Fact]
    public async Task RoutesParamsMethodsAndErrors()
    {
        var port = Port();
        T.New("rest_echo", T.Chain("rest_echo", [T.Js("s", "msg={'id':metadata.id,'q':metadata.q,'data':msg}; return {'msg':msg,'metadata':metadata,'msgType':msgType};")], []));
        var ep = New(port);
        ep.Map("GET", Echo("/api/{id}", "rest_echo"));
        ep.Map("POST", Echo("/api/:id/save", "rest_echo"), Echo("/missing", "no_such_chain"));
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        var get = (Dict)GoJson.Parse(await Http.GetStringAsync(b + "/api/7?q=x", TestContext.Current.CancellationToken))!;
        Assert.Equal(("7", "x"), (get["id"], get["q"]));
        using (var post = await Http.PostAsJsonAsync(b + "/api/8/save", new { a = 1 }, cancellationToken: TestContext.Current.CancellationToken))
        {
            Assert.Equal("application/json", post.Content.Headers.ContentType!.MediaType);
            var r = (Dict)GoJson.Parse(await post.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
            Assert.Equal("8", r["id"]);
            Assert.Equal(1.0, ((Dict)r["data"]!)["a"]);
        }
        using (var miss = await Http.PostAsync(b + "/missing", new StringContent("x"), TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, miss.StatusCode);
            Assert.Contains("rule chain not found", await miss.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync(b + "/nope", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Http.DeleteAsync(b + "/api/7", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.MovedPermanently, (await Http.GetAsync(b + "/api/7/", TestContext.Current.CancellationToken)).StatusCode);
        // Routes can be added and removed while running.
        ep.AddRouter(Echo("/late", "rest_echo"), "GET");
        Assert.Equal(HttpStatusCode.OK, (await Http.GetAsync(b + "/late", TestContext.Current.CancellationToken)).StatusCode);
        ep.RemoveRouter("GET:/late");
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync(b + "/late", TestContext.Current.CancellationToken)).StatusCode);
        Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("GET:/late"));
        Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(Echo("/x", "rest_echo")));
        ep.Destroy();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Http.GetAsync(b + "/api/7", TestContext.Current.CancellationToken));
        T.Del("rest_echo");
    }

    [Fact]
    public async Task Cors_And_StaticFiles_BlockTraversal()
    {
        var port = Port();
        var dir = Directory.CreateTempSubdirectory("rulego");
        File.WriteAllText(Path.Combine(dir.FullName, "a.txt"), "hello");
        var ep = New(port, c => c["allowCors"] = true);
        ep.RegisterStaticFiles("/ui/*filepath=" + dir.FullName);
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        Assert.Equal("hello", await Http.GetStringAsync(b + "/ui/a.txt", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync(b + "/ui/..%2f..%2fetc%2fpasswd", TestContext.Current.CancellationToken)).StatusCode);
        using var pre = new HttpRequestMessage(HttpMethod.Options, b + "/any");
        pre.Headers.Add("Access-Control-Request-Method", "GET");
        using var r = await Http.SendAsync(pre, TestContext.Current.CancellationToken);
        Assert.Equal((HttpStatusCode.NoContent, "*"), (r.StatusCode, r.Headers.GetValues("Access-Control-Allow-Origin").Single()));
        ep.Destroy();
        dir.Delete(true);
    }

    [Fact]
    public async Task ChainEndpoint_Reload_And_SharedRef()
    {
        var port = Port();
        string Dsl(string path, string server) => $$$"""
{"ruleChain":{"id":"ep_chain","root":true},"metadata":{"endpoints":[{"id":"e1","type":"endpoint/http","configuration":{"server":"{{{server}}}"},
 "routers":[{"id":"r1","params":["GET"],"from":{"path":"{{{path}}}"},"to":{"path":"ep_chain","wait":true,"processors":["responseToBody"]}}]}],
 "nodes":[{"id":"s","type":"jsTransform","configuration":{"jsScript":"msg='ok'; return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':'TEXT'};"}}]}}
""";
        var e = T.New("ep_chain", Dsl("/v1", $"127.0.0.1:{port}"));
        Assert.Equal("ok", await Http.GetStringAsync($"http://127.0.0.1:{port}/v1", TestContext.Current.CancellationToken));
        Assert.True(e.RootRuleChainCtx!.Resources.TryLookup("e1", out _));
        Assert.Equal(NodeStatus.Connected, ((IChainStatuses)e.RootRuleChainCtx).Statuses()["e1"].Status);
        e.ReloadSelf(Dsl("/v2", $"127.0.0.1:{port}"));
        Assert.Equal("ok", await Http.GetStringAsync($"http://127.0.0.1:{port}/v2", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync($"http://127.0.0.1:{port}/v1", TestContext.Current.CancellationToken)).StatusCode);
        T.Del("ep_chain");

        // Borrow a server from the node pool.
        var shared = Port();
        var pool = new NodePool();
        pool.NewFromEndpoint(GoJson.Deserialize<EndpointDsl>($$$"""{"id":"srv","type":"endpoint/http","configuration":{"server":"127.0.0.1:{{{shared}}}"}}"""));
        T.New("ep_chain", Dsl("/v3", "ref://srv"), T.Config(c => c.NodePool = pool));
        Assert.Equal("ok", await Http.GetStringAsync($"http://127.0.0.1:{shared}/v3", TestContext.Current.CancellationToken));
        T.Del("ep_chain");
        Assert.Equal(HttpStatusCode.NotFound, (await Http.GetAsync($"http://127.0.0.1:{shared}/v3", TestContext.Current.CancellationToken)).StatusCode);
        Assert.ThrowsAny<RuleGoException>(() => pool.NewFromEndpoint(new EndpointDsl { Id = "srv", Type = "endpoint/http" }));
        // Go TestRestSharedNodeLifecycleManagement: reloading the pooled server applies the new configuration,
        // borrowers keep using it, and Del releases it.
        Assert.Same(pool.GetInstance("srv"), pool.GetInstance("srv"));
        pool.Get("srv")!.ReloadSelf($$$"""{"id":"srv","type":"endpoint/http","configuration":{"server":"127.0.0.1:{{{shared}}}","allowCors":true}}""");
        T.New("ep_chain", Dsl("/v4", "ref://srv"), T.Config(c => c.NodePool = pool));
        Assert.Equal("ok", await Http.GetStringAsync($"http://127.0.0.1:{shared}/v4", TestContext.Current.CancellationToken));
        using var preflight = new HttpRequestMessage(HttpMethod.Options, $"http://127.0.0.1:{shared}/v4");
        preflight.Headers.Add("Origin", "http://x.test");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        Assert.True((await Http.SendAsync(preflight, TestContext.Current.CancellationToken)).Headers.Contains("Access-Control-Allow-Origin"));
        T.Del("ep_chain");
        pool.Del("srv");
        Assert.Empty(pool.GetAll());
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Http.GetAsync($"http://127.0.0.1:{shared}/v4", TestContext.Current.CancellationToken));
        pool.Stop();
    }

    /// <summary>
    /// Go TestEndpointAspectOnCreatedAndDestroy, TestEndpointAspectReload, TestEndpointAspectSyncResources and
    /// TestRuleChainEndpointChanges, end to end. As in Go's engine, a chain reload first runs the destroy aspects
    /// (RuleChainCtx.ReloadSelfFromDef → EndpointAspect.OnDestroy empties the set) and then OnReload, so every declared
    /// endpoint is rebuilt; removed ones are closed and unregistered, added ones started and registered.
    /// </summary>
    [Fact]
    public async Task ChainEndpoints_ReloadDiff_KeepRecreateRemoveAdd()
    {
        var (p1, p2, p3) = (Port(), Port(), Port());
        static string Ep(string id, int port, string path) =>
            $$$"""{"id":"{{{id}}}","type":"endpoint/http","configuration":{"server":"127.0.0.1:{{{port}}}"},"routers":[{"id":"r","params":["GET"],"from":{"path":"{{{path}}}"},"to":{"path":"ep_diff","wait":true,"processors":["responseToBody"]}}]}""";
        static string Dsl(params string[] eps) => $$$"""
{"ruleChain":{"id":"ep_diff","root":true},"metadata":{"endpoints":[{{{string.Join(",", eps)}}}],
 "nodes":[{"id":"s","type":"jsTransform","configuration":{"jsScript":"return {'msg':'ok','metadata':metadata,'msgType':msgType,'dataType':'TEXT'};"}}]}}
""";
        object? Res(IRuleEngine e, string id) => e.RootRuleChainCtx!.Resources.TryLookup(id, out var r) ? r : null;
        async Task<HttpStatusCode?> Get(int port, string path)
        {
            try { using var r = await Http.GetAsync($"http://127.0.0.1:{port}{path}"); return r.StatusCode; }
            catch (HttpRequestException) { return null; }
        }

        var e = T.New("ep_diff", Dsl(Ep("a", p1, "/a"), Ep("b", p2, "/b")));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await Get(p1, "/a"), await Get(p2, "/b")));
        var a0 = Res(e, "a");
        Assert.NotNull(a0);
        Assert.NotNull(Res(e, "b"));

        e.ReloadSelf(Dsl(Ep("a", p1, "/a"), Ep("b", p2, "/b")));
        Assert.NotSame(a0, Res(e, "a")); // rebuilt, on the same port
        Assert.NotNull(Res(e, "b"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await Get(p1, "/a"), await Get(p2, "/b")));
        a0 = Res(e, "a");

        e.ReloadSelf(Dsl(Ep("a", p1, "/a2"), Ep("c", p3, "/c")));
        Assert.NotSame(a0, Res(e, "a"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotFound), (await Get(p1, "/a2"), await Get(p1, "/a")));
        Assert.Null(Res(e, "b")); // removed: unregistered and its server closed
        Assert.Null(await Get(p2, "/b"));
        Assert.NotNull(Res(e, "c")); // added: registered and started
        Assert.Equal(HttpStatusCode.OK, await Get(p3, "/c"));

        e.ReloadSelf(Dsl());
        Assert.Equal((null, null), (Res(e, "a"), Res(e, "c")));
        Assert.Equal((null, null), (await Get(p1, "/a2"), await Get(p3, "/c")));
        T.Del("ep_diff");
    }

    [Fact]
    public async Task DynamicEndpoint_RetriesStartInBackground()
    {
        var port = Port();
        DynamicEndpoint.StartRetryInterval = TimeSpan.FromMilliseconds(100);
        var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        blocker.Start();
        var d = DynamicEndpoint.FromDsl($$$"""{"id":"retry","type":"rest","configuration":{"server":"127.0.0.1:{{{port}}}"}}""");
        await d.StartAsync();
        Assert.Equal(NodeStatus.Reconnecting, d.ConnectionStatus().Status);
        blocker.Stop();
        await T.Until(() => d.ConnectionStatus().Status == NodeStatus.Connected);
        d.Destroy();
    }

    [Fact]
    public async Task DynamicEndpoint_Dispose_EndsTheRetry()
    {
        var port = Port();
        DynamicEndpoint.StartRetryInterval = TimeSpan.FromMilliseconds(50);
        var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        blocker.Start();
        var d = DynamicEndpoint.FromDsl($$$"""{"id":"retry_dispose","type":"rest","configuration":{"server":"127.0.0.1:{{{port}}}"}}""");
        using (d)
        {
            await d.StartAsync();
            Assert.Equal(NodeStatus.Reconnecting, d.ConnectionStatus().Status);
        }
        blocker.Stop();
        // Several retry intervals pass with the port free: a retry still running would take it.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.NotEqual(NodeStatus.Connected, d.ConnectionStatus().Status);
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
        d.Dispose();
    }
}

public class ScheduleTests
{
    [Theory]
    [InlineData("*/5 * * * * *", "2026-01-01 00:00:00", "2026-01-01 00:00:05")]
    [InlineData("0 0 12 * * *", "2026-01-01 12:00:00", "2026-01-02 12:00:00")]
    [InlineData("0 30 8 * * MON-FRI", "2026-01-02 09:00:00", "2026-01-05 08:30:00")]
    [InlineData("0 0 0 29 2 *", "2026-01-01 00:00:00", "2028-02-29 00:00:00")]
    [InlineData("0 0 0 13 * 5", "2026-01-01 00:00:00", "2026-01-02 00:00:00")] // restricted day-of-month OR day-of-week
    [InlineData("0 0 0 1 JAN *", "2026-03-01 00:00:00", "2027-01-01 00:00:00")] // first name of a field, offset by its minimum
    [InlineData("0 0 0 1 mar *", "2026-01-01 00:00:00", "2026-03-01 00:00:00")]
    [InlineData("0 0 0 * * SUN", "2026-01-01 00:00:00", "2026-01-04 00:00:00")] // 2026-01-01 is a Thursday
    [InlineData("@hourly", "2026-01-01 10:20:30", "2026-01-01 11:00:00")]
    [InlineData("@every 1m30s", "2026-01-01 00:00:00", "2026-01-01 00:01:30")]
    public void CronNext(string spec, string from, string expected) =>
        Assert.Equal(DateTime.Parse(expected), Cron.Parse(spec).Next(DateTime.Parse(from)));

    [Theory, InlineData(""), InlineData("*"), InlineData("* * * * *"), InlineData("61 * * * * *"), InlineData("5-1 * * * * *"), InlineData("*/0 * * * * *"), InlineData("@bogus"), InlineData("@every x")]
    public void CronInvalid(string spec) => Assert.ThrowsAny<RuleGoException>(() => Cron.Parse(spec));

    [Fact]
    public async Task FiresWithParams_And_RemoveStops()
    {
        var hits = new ConcurrentQueue<RuleMsg>();
        Components.Action.FunctionsNode.Functions.Register("tick", (c, m) => { hits.Enqueue(m); c.TellSuccess(m); });
        T.New("sched", T.Chain("sched", ["""{"id":"s","type":"functions","configuration":{"functionName":"tick"}}"""], []));
        var ep = EndpointRegistry.Default.New("schedule", T.Config());
        var id = ep.AddRouter(new Router().From("*/1 * * * * *").To("chain:sched").End(), """{"a":1}""", "JSON", new Dict { ["k"] = "v" });
        await ep.StartAsync();
        await T.Until(() => hits.Count >= 2);
        Assert.True(hits.TryPeek(out var m));
        Assert.Equal(("""{"a":1}""", "JSON", "v", "endpoint/schedule"), (m!.GetData(), m.DataType, m.Metadata["k"], m.Metadata[Keys.TriggerSource]));
        ep.RemoveRouter(id);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var n = hits.Count;
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.Equal(n, hits.Count);
        Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("abc"));
        Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router().From("bad").End()));
        ep.Destroy();
        await Assert.ThrowsAnyAsync<RuleGoException>(ep.StartAsync);
        T.Del("sched");
    }

    [Fact]
    public async Task SharedLocker_FiresOncePerSlot()
    {
        var hits = 0;
        Components.Action.FunctionsNode.Functions.Register("once", (c, m) => { Interlocked.Increment(ref hits); c.TellSuccess(m); });
        T.New("sched_once", T.Chain("sched_once", ["""{"id":"s","type":"functions","configuration":{"functionName":"once"}}"""], []));
        var locker = new LocalLocker();
        var eps = Enumerable.Range(0, 3).Select(_ =>
        {
            var ep = EndpointRegistry.Default.New("schedule", T.Config(c => c.Locker = locker));
            ep.AddRouter(new Router { Id = "r" }.From("*/1 * * * * *").To("chain:sched_once").End(), "{}");
            return ep;
        }).ToList();
        foreach (var e in eps) await e.StartAsync();
        await Task.Delay(2300, TestContext.Current.CancellationToken);
        foreach (var e in eps) e.Destroy();
        Assert.InRange(hits, 2, 3);
        T.Del("sched_once");
    }

    /// <summary>The once-per-slot guard is scoped by owner, chain and router, so only true replicas are deduplicated.</summary>
    [Theory]
    [InlineData("router")]
    [InlineData("owner")]
    [InlineData("chain")]
    public async Task SharedLocker_IsolatesDistinctSchedules(string differ)
    {
        var hits = 0;
        Components.Action.FunctionsNode.Functions.Register("iso_" + differ, (c, m) => { Interlocked.Increment(ref hits); c.TellSuccess(m); });
        var chain = "sched_iso_" + differ;
        T.New(chain, T.Chain(chain, ["""{"id":"s","type":"functions","configuration":{"functionName":"FN"}}""".Replace("FN", "iso_" + differ)], []));
        var locker = new LocalLocker();
        var eps = Enumerable.Range(0, 2).Select(i =>
        {
            var config = T.Config(c => { c.Locker = locker; c.Logger = null; c.Owner = differ == "owner" ? "tenant" + i : "tenant"; });
            var conf = differ == "chain" ? new Configuration { [Keys.RuleChainDefinition] = new RuleChain { Info = new() { Id = "chain" + i } } } : null;
            var ep = EndpointRegistry.Default.New("schedule", config, conf);
            ep.AddRouter(new Router { Id = differ == "router" ? "r" + i : "r" }.From("*/1 * * * * *").To("chain:" + chain).End(), "{}");
            return ep;
        }).ToList();
        foreach (var e in eps) await e.StartAsync();
        await Task.Delay(2300, TestContext.Current.CancellationToken);
        foreach (var e in eps) e.Destroy();
        Assert.InRange(hits, 4, 6);
        T.Del(chain);
    }

    public static TheoryData<object?[], string, string, string> TickParams => new()
    {
        { [], "", "JSON", "" },
        { [null], "", "JSON", "" },
        { ["B0"], "B0", "JSON", "" },
        { ["B0", null], "B0", "JSON", "" },
        { ["B1", "TEXT"], "B1", "TEXT", "" },
        { ["B2", DataTypes.Binary], "B2", "BINARY", "" },
        { ["B3", 42], "B3", "42", "" },
        { ["B4", "JSON", new Dictionary<string, string> { ["k"] = "v" }], "B4", "JSON", "k=v" },
        { ["B5", "JSON", new Dict { ["k2"] = 7 }], "B5", "JSON", "k2=7" },
        { ["B6", "JSON", """{"k3":"v3"}"""], "B6", "JSON", "k3=v3" },
        { ["B7", "JSON", "not-json"], "B7", "JSON", "" },
        { ["B8", "JSON", ""], "B8", "JSON", "" },
        { ["B9", "JSON", null], "B9", "JSON", "" },
    };

    /// <summary>Go TestScheduleHandlerParams: router params become the tick message body, data type and metadata.</summary>
    [Theory]
    [MemberData(nameof(TickParams))]
    public async Task TickMessage_FromParams(object?[] args, string body, string dataType, string meta)
    {
        var ep = (ScheduleEndpoint)EndpointRegistry.Default.New("schedule", T.Config(c => c.Logger = null));
        RuleMsg? got = null;
        var r = new Router().From("*/1 * * * * *").Transform((_, e) => { got = e.In.GetMsg(); return true; }).End();
        ep.AddRouter(r, args);
        await ep.FireAsync(r);
        Assert.Equal((body, dataType), (got!.GetData(), got.DataType));
        Assert.Equal("endpoint/schedule", got.Metadata[Keys.TriggerSource]);
        var extra = got.Metadata.Values().Where(kv => kv.Key != Keys.TriggerSource).Select(kv => $"{kv.Key}={kv.Value}");
        Assert.Equal(meta, string.Join(",", extra));
        ep.Destroy();
    }

    /// <summary>Go TestScheduleEndPoint (validation, ids, a router added while running), TestScheduleMetaMethods,
    /// TestScheduleHandlerPanicRecovered, TestScheduleAddRouterInvalidCronWithLocker, TestScheduleOnceJobRouterIdFallback.</summary>
    [Fact]
    public async Task Validation_Meta_LiveAdd_PanicRecovered()
    {
        var ep = (ScheduleEndpoint)EndpointRegistry.Default.New("schedule", T.Config(c => { c.Logger = null; c.Locker = new LocalLocker(); }));
        Assert.Equal(("endpoint/schedule", "endpoint"), (ep.Type, ((ICategory)ep).Category));
        Assert.NotEqual("", ep.Id);
        Assert.NotNull(ep.Def().RouterForm?.Params);
        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(null!)).Message);
        Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router()));
        Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(new Router { Id = "bad" }.From("not-a-cron").End()));
        Assert.Equal("aa it is an illegal routing id", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("aa")).Message);

        var first = 0;
        ep.AddRouter(new Router().From("*/1 * * * * *").Transform((_, _) => { Interlocked.Increment(ref first); return true; }).End()); // no id: the once key falls back to the path
        // Id-less routers use the cron text as their once-per-slot key (as in Go), so equal texts would share one slot.
        var boom = new Router().From("0/1 * * * * *").Transform((_, _) => throw new InvalidOperationException("panic")).End();
        ep.AddRouter(boom);
        await ep.FireAsync(boom); // a throwing processor is logged, not propagated
        await ep.StartAsync();
        var late = 0;
        ep.AddRouter(new Router().From("* * * * * *").Transform((_, _) => { Interlocked.Increment(ref late); return true; }).End());
        await T.Until(() => first > 0 && late > 0, 4000); // a router added while running fires too
        ep.Destroy();
        Assert.Equal("cron has not been initialized yet", (await Assert.ThrowsAnyAsync<RuleGoException>(ep.StartAsync)).Message);
    }

    [Fact]
    public async Task RouterIds_TextParams_AndFailingTargetKeepsFiring()
    {
        var ep = EndpointRegistry.Default.New("schedule", T.Config(c => c.Logger = null));
        Assert.Equal("1", ep.AddRouter(new Router().From("*/1 * * * * *").To("chain:none").End()));
        var hits = new ConcurrentQueue<RuleMsg>();
        var calls = 0;
        Assert.Equal("2", ep.AddRouter(new Router().From("*/1 * * * * *").Transform((_, e) =>
        {
            hits.Enqueue(e.In.GetMsg()!);
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("handler failure");
            return true;
        }).End(), "plain", "TEXT"));
        Assert.NotNull(((IComponentDef)ep).Def().RouterForm!.Params);
        await ep.StartAsync();
        await T.Until(() => hits.Count >= 2, 4000);
        Assert.Equal(("plain", "TEXT"), (hits.First().GetData(), hits.First().DataType));
        ep.Destroy();
    }
}
