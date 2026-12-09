using RuleGo.Endpoints;
namespace RuleGo.Tests.Endpoints;

/// <summary>Ported from endpoint/endpoint_test.go, impl tests, pool/registry tests and builtin/processor.</summary>
public class EndpointCoreTests
{
    private sealed class Fake(byte[]? body = null, string from = "/api/test") : MessageBase
    {
        public int Status;
        public override byte[] Body() => BodyBytes.Length > 0 ? BodyBytes : body ?? [];
        public override string From() => from;
        public override void SetStatusCode(int statusCode) => Status = statusCode;
        protected override RuleMsg CreateMsg() => RuleMsg.FromBytes(0, from, DataTypes.Json, null, body ?? []);
        public string Text => Encoding.UTF8.GetString(Body());
    }

    private static (Fake In, Fake Out) RunP(Processors set, string name, Fake? i = null, Fake? o = null)
    {
        (i, o) = (i ?? new(), o ?? new());
        Assert.True(set.Get(name)!(new Router(), new Exchange(i, o)));
        return (i, o);
    }

    [Theory]
    [InlineData("setJsonDataType", "JSON", "application/json")]
    [InlineData("setTextDataType", "TEXT", "text/plain")]
    [InlineData("setBinaryDataType", "BINARY", "application/octet-stream")]
    public void Processors_SetDataType(string name, string type, string contentType)
    {
        var (i, o) = RunP(Processors.In, name);
        Assert.Equal((type, contentType), (i.GetMsg()!.DataType, o.GetHeader("Content-Type")));
    }

    [Fact]
    public void Processors_HeadersHexAndResponses()
    {
        var f = new Fake();
        f.SetHeader("X-Token", "abc");
        f.SetMsg(T.Msg("T", "d", T.Md(("existing", "kept"))));
        RunP(Processors.In, "headersToMetadata", f);
        Assert.Equal(("abc", "kept"), (f.GetMsg()!.Metadata.GetValue("X-Token"), f.GetMsg()!.Metadata.GetValue("existing")));
        var hex = new Fake([1, 0xab, 0xff], "/device/01");
        RunP(Processors.In, "toHex", hex);
        Assert.Equal(("TEXT", "01ABFF", "/device/01"), (hex.GetMsg()!.DataType, hex.GetMsg()!.GetData(), hex.GetMsg()!.Metadata.GetValue("topic")));

        var err = new Fake { Error = new RuleGoException("bad request") };
        RunP(Processors.Out, "responseToBody", null, err);
        Assert.Equal((400, "bad request"), (err.Status, err.Text));
        var ok = new Fake();
        ok.SetMsg(T.Msg("T", """{"ok":true}"""));
        RunP(Processors.Out, "responseToBody", null, ok);
        Assert.Equal(("application/json", """{"ok":true}"""), (ok.GetHeader("Content-Type"), ok.Text));
        var csv = new Fake();
        csv.SetHeader("Content-Type", "text/csv");
        csv.SetMsg(T.Msg("T", "hello", dataType: DataTypes.Text));
        RunP(Processors.Out, "responseToBody", null, csv);
        Assert.Equal(("text/csv", "hello"), (csv.GetHeader("Content-Type"), csv.Text));
        var md = new Fake();
        md.SetMsg(T.Msg("T", "x", T.Md(("X-Custom", "v1"))));
        RunP(Processors.Out, "metadataToHeaders", null, md);
        Assert.Equal("v1", md.GetHeader("X-Custom"));
        // An error answers 400 with the message; no message leaves the body as it was.
        var denied = new Fake { Error = new RuleGoException("denied") };
        RunP(Processors.Out, "metadataToHeaders", null, denied);
        Assert.Equal((400, "denied"), (denied.Status, denied.Text));
        foreach (var name in (string[])["responseToBody", "metadataToHeaders"])
        {
            var keep = new MessageBase(); // no message on the response
            keep.SetBody("old"u8.ToArray());
            Assert.True(Processors.Out.Get(name)!(new Router(), new Exchange(new Fake(), keep)));
            Assert.Equal("old", Encoding.UTF8.GetString(keep.Body()));
        }

        var p = new Processors();
        p.Register("p1", (_, _) => true);
        p.RegisterAll([KeyValuePair.Create<string, Process>("p2", (_, _) => true)]);
        p.Unregister("p2", "missing");
        Assert.True(p.Get("p1") is not null && p.Get("p2") is null);
        foreach (var n in (string[])["headersToMetadata", "setJsonDataType", "setTextDataType", "setBinaryDataType", "toHex"]) Assert.Contains(n, Processors.In.Names);
        foreach (var n in (string[])["responseToBody", "metadataToHeaders"]) Assert.Contains(n, Processors.Out.Names);
    }

    // ---- router flow ----
    private sealed class Echo : EndpointBase
    {
        public static int FailFirst, Starts;
        public static Configuration? Captured;
        public override string Type => "endpoint/echo-test";
        public override string Id => "echo";
        public override INode New() => new Echo();
        public override void Init(Config ruleConfig, Configuration configuration) { Logger = null; Captured = configuration; }
        public override Task StartAsync() => Interlocked.Increment(ref Starts) <= FailFirst ? throw new RuleGoException("flaky") : Task.CompletedTask;
        public override string AddRouter(Router router, params object?[] args) { EnsureRouterId(router); RouterStorage[router.Id] = router; return router.Id; }
        public override void RemoveRouter(string routerId, params object?[] args) => RouterStorage.TryRemove(routerId, out _);
        public Task Send(Router r, Exchange e) => DoProcessAsync(Context.Background, r, e);
        public static string RouterId(Router r) => EnsureRouterId(r);
        public static RuleChain? ChainDef(Configuration c) => GetRuleChainDefinition(c);
        public void Fire(string name) => OnEventHandler?.Invoke(name);
    }

    /// <summary>
    /// Go endpoint/pool_test.go TestNew and TestFactory: a pooled HTTP endpoint built from testdata DSL is reloaded with new
    /// routes, restarted, has a router replaced, moves to another port, is reloaded pool-wide and deleted.
    /// </summary>
    [Fact]
    public async Task Pool_New_Reload_Restart_ReplaceRouter_PortMove_Factory()
    {
        var (p1, p2) = (Net.Port(), Net.Port());
        var chain = T.New("pool01_" + p1, T.Rule("filter_node.json"));
        string Ep(string file, int port) => File.ReadAllText(T.Data("endpoint/" + file)).Replace("9090", port.ToString());
        using var http = new HttpClient();
        async Task<bool> Ok(int port, string path)
        {
            try
            {
                using var r = await http.PostAsync($"http://127.0.0.1:{port}{path}/{chain.Id}", new StringContent("""{"name":"lala","temperature":60}""", Encoding.UTF8, "application/json"));
                return r.IsSuccessStatusCode;
            }
            catch (HttpRequestException) { return false; }
        }

        var pool = new EndpointPool();
        Assert.ThrowsAny<Exception>(() => pool.New("e_http", "", e => e.Config = T.Pooled()));
        var ep = pool.New("e_http", Ep("http_01.json", p1), e => e.Config = T.Pooled());
        await ep.StartAsync();
        Assert.Equal(GoJson.Serialize(GoJson.Deserialize<EndpointDsl>(Ep("http_01.json", p1))), ep.Dsl());
        Assert.True(await Ok(p1, "/api/v1/test"));

        ep.Reload(Ep("http_02.json", p1));
        Assert.Equal((false, true), (await Ok(p1, "/api/v1/test"), await Ok(p1, "/api/v2/test")));
        ep.Reload(Ep("http_02.json", p1), e => e.Restart = true);
        Assert.Equal((false, true), (await Ok(p1, "/api/v1/test"), await Ok(p1, "/api/v2/test")));

        ep.AddOrReloadRouter("""{"id":"r1","params":["post"],"from":{"path":"/api/v3/test/:chainId"},"to":{"path":"${chainId}"}}""");
        Assert.Equal((false, true), (await Ok(p1, "/api/v2/test"), await Ok(p1, "/api/v3/test")));

        pool.Get("e_http")!.Reload(Ep("http_02.json", p2));
        Assert.Equal((false, true), (await Ok(p1, "/api/v2/test"), await Ok(p2, "/api/v2/test")));
        pool.Reload();
        Assert.True(await Ok(p2, "/api/v2/test"));
        Assert.Equal("e_http", Assert.Single(pool.Entries).Key);
        pool.Del("e_http");
        Assert.Null(pool.Get("e_http"));
        Assert.Empty(pool.Entries);
        Assert.False(await Ok(p2, "/api/v2/test"));

        // TestFactory: from DSL, from definition, and by (alias) type.
        var ep1 = DynamicEndpoint.FromDsl(Ep("http_01.json", p1), e => e.Config = T.Pooled());
        var def = ep1.Definition;
        Assert.Equal("e1", def.Id);
        ep1.Destroy();
        var ep2 = DynamicEndpoint.FromDef(def, e => e.Config = T.Pooled());
        Assert.Equal(GoJson.Serialize(def), ep2.Dsl());
        ep2.Destroy();
        Assert.Equal(RuleGo.Endpoints.Rest.RestEndpoint.TypeName, EndpointRegistry.Default.New("http", T.Config(c => c.Logger = null), new() { ["name"] = "lala" }).Type);
        T.Del(chain.Id);
    }

    /// <summary>Go TestRegistry, TestNewFromRegistry, TestRegistryNewInitError and TestEndpointAliases.</summary>
    [Fact]
    public void Registry_Register_New_Unregister_InitError_Aliases()
    {
        var reg = new EndpointRegistry();
        reg.Register(new Echo());
        Assert.Equal("the component already exists. componentType=endpoint/echo-test", Assert.ThrowsAny<RuleGoException>(() => reg.Register(new Echo())).Message);
        Assert.IsType<Echo>(reg.New("endpoint/echo-test", T.Config()));
        reg.New("endpoint/echo-test", T.Config(), new() { ["name"] = "lala" });
        Assert.Equal("lala", Echo.Captured!["name"]);
        Assert.Equal("component not found. componentType=endpoint/unknown", Assert.ThrowsAny<RuleGoException>(() => reg.New("endpoint/unknown", T.Config())).Message);
        Assert.Equal("component not found. componentType=endpoint/unknown", Assert.ThrowsAny<RuleGoException>(() => reg.Unregister("endpoint/unknown")).Message);
        reg.Unregister("endpoint/echo-test");
        Assert.Equal("component not found. componentType=endpoint/echo-test", Assert.ThrowsAny<RuleGoException>(() => reg.New("endpoint/echo-test", T.Config())).Message);

        var cfg = T.Config(c => c.Logger = null);
        Assert.IsType<RuleGo.Endpoints.Rest.RestEndpoint>(EndpointRegistry.Default.New(RuleGo.Endpoints.Rest.RestEndpoint.TypeName, cfg, new() { ["server"] = ":9090" }));
        Assert.IsType<RuleGo.Endpoints.WebSocket.WebSocketEndpoint>(EndpointRegistry.Default.New(RuleGo.Endpoints.WebSocket.WebSocketEndpoint.TypeName, cfg, new() { ["server"] = ":9090" }));
        Assert.ThrowsAny<Exception>(() => EndpointRegistry.Default.New("endpoint/net", cfg, new() { ["maxPacketSize"] = "not-a-number" }));
        foreach (var (alias, type) in (ValueTuple<string, string>[])[("http", "endpoint/http"), ("rest", "endpoint/http"), ("ws", "endpoint/ws"), ("websocket", "endpoint/ws"),
                     ("mqtt", "endpoint/mqtt"), ("net", "endpoint/net"), ("tcp", "endpoint/net"), ("schedule", "endpoint/schedule"), ("timer", "endpoint/schedule")])
            Assert.Equal(type, EndpointRegistry.Default.New(alias, cfg, new() { ["server"] = ":9090" }).Type);
        foreach (var type in (string[])["endpoint/http", "endpoint/ws", "endpoint/schedule"]) Assert.Equal(type, EndpointRegistry.Default.New(type, cfg, new() { ["server"] = ":9090" }).Type);
        Assert.ThrowsAny<RuleGoException>(() => EndpointRegistry.Default.New("nonexistent", cfg));
    }

    /// <summary>Go TestFromToAccessors, TestRouterAccessors and TestBaseEndpointUtilities.</summary>
    [Fact]
    public async Task Router_From_To_And_EndpointBase_Accessors()
    {
        var from = new Router().From("/from", new Configuration { ["k"] = "v" });
        Assert.Equal("v", from.Configuration["k"]);
        Assert.Null(new Router().From("/x").ToFlow);
        var to = from.To("chain:${chainId}");
        Assert.True(to.HasVars);
        Assert.Equal("${chainId}", to.Path);
        Assert.Equal("aa", to.Resolve(new Dictionary<string, string> { ["chainId"] = "aa" }));
        Assert.Equal("abc", new Router().From("/x").To("chain:abc").Resolve(new Dictionary<string, string> { ["chainId"] = "zz" }));
        Assert.False(to.IsWait);
        Assert.True(to.Wait().IsWait);
        Assert.False(to.Wait(false).IsWait);
        Assert.Empty(to.Options);
        Assert.Single(to.SetOptions(Options.OnEnd((_, _, _, _) => { })).Options);

        var router = new Router();
        Assert.Equal("", router.FromPath);
        Assert.Null(router.FromFlow);
        router.From("/f");
        Assert.Equal("/f", router.FromPath);
        router.Id = "rid";
        Assert.Null(router.Definition);
        router.Definition = new() { Id = "rid" };
        Assert.Equal("rid", router.Definition.Id);
        Assert.Empty(router.Params);
        router.Params = ["GET", 1];
        Assert.Equal(["GET", 1], router.Params);
        var ex = new Exchange(new MessageBase(), new MessageBase());
        Assert.Same(RuleEnginePool.Default, router.GetPool(ex));
        var other = new RuleEnginePool();
        router.RuleEnginePoolFunc = _ => other;
        Assert.Same(other, router.GetPool(ex)); // the per-exchange function wins
        router.RuleEnginePoolFunc = null;
        router.RuleEnginePool = other;
        Assert.Same(other, router.GetPool(ex));

        var ep = new Echo();
        ep.Init(T.Config(), []);
        string? fired = null;
        ep.Fire("ignored"); // no handler: no-op
        ep.SetOnEvent((e, _) => fired = e);
        ep.Fire("evt");
        Assert.Equal("evt", fired);
        Assert.Equal("/a/b", Echo.RouterId(new Router().From("/a/b").End()));
        Assert.Equal("keep", Echo.RouterId(new Router { Id = "keep" }.From("/a/b").End()));
        ep.AddRouter(new Router { Id = "in-store" }.From("/x").End());
        Assert.True(ep.RouterStorage.ContainsKey("in-store"));
        Assert.False(ep.RouterStorage.ContainsKey("absent"));
        // Destroy drops interceptors and routers.
        ep.AddInterceptors((_, _) => false);
        var ran = false;
        var r = new Router().From("/y").Process((_, _) => ran = true).End();
        await ep.Send(r, new(new Fake("{}"u8.ToArray()), new Fake()));
        Assert.False(ran);
        ep.Destroy();
        Assert.Empty(ep.RouterStorage);
        await ep.Send(r, new(new Fake("{}"u8.ToArray()), new Fake()));
        Assert.True(ran);
        var chainDef = new RuleChain();
        Assert.Same(chainDef, Echo.ChainDef(new() { [Keys.RuleChainDefinition] = chainDef, ["wrongType"] = "x" }));
        Assert.Null(Echo.ChainDef(new() { [Keys.RuleChainDefinition] = "wrong type" }));
        Assert.Null(Echo.ChainDef([]));
    }

    /// <summary>Go TestDoProcessCancellationGates and TestDoProcessContextFuncNilResult.</summary>
    [Fact]
    public async Task DoProcess_CancellationGates_And_NilContextFunc()
    {
        var ep = new Echo();
        ep.Init(T.Config(), []);
        Fake Out() => new();
        Exchange Ex(Fake o) => new(new Fake("{}"u8.ToArray()), o);
        // A cancelled base context aborts before anything runs.
        var dead = Context.Background.WithCancel();
        dead.Cancel();
        var ran = false;
        var o = Out();
        await ep.DoProcessAsync(dead.Context, new Router().From("/x").Process((_, _) => ran = true).To("chain:default").End(), Ex(o));
        Assert.False(ran);
        Assert.Contains("processing cancelled", o.Error!.Message);

        // Each later gate: the context is cancelled by the stage before it.
        async Task<string> Gate(Action<EndpointBase, CancelHandle> interceptors, Func<CancelHandle, Process> fromStep)
        {
            var h = Context.Background.WithCancel();
            var e = new Echo();
            e.Init(T.Config(), []);
            interceptors(e, h);
            var router = new Router { ContextFunc = (_, _) => h.Context }.From("/x").Process(fromStep(h)).To("chain:default").End();
            var res = Out();
            await e.DoProcessAsync(Context.Background, router, Ex(res));
            return res.Error!.Message;
        }
        Process pass = (_, _) => true;
        Assert.Contains("cancelled during interceptor", await Gate((e, h) => e.AddInterceptors((_, _) => { h.Cancel(); return true; }, pass), _ => pass));
        Assert.Contains("cancelled before From", await Gate((e, h) => e.AddInterceptors((_, _) => { h.Cancel(); return true; }), _ => pass));
        Assert.Contains("cancelled before To", await Gate((_, _) => { }, h => (_, _) => { h.Cancel(); return true; }));

        // A ContextFunc that returns null falls back to the background context: no error.
        o = Out();
        ran = false;
        await ep.DoProcessAsync(Context.Background, new Router { ContextFunc = (_, _) => null }.From("/x").Process((_, _) => ran = true).End(), Ex(o));
        Assert.True(ran);
        Assert.Null(o.Error);
    }

    /// <summary>Go TestToMissingPath and TestExecutorNilFromAndTo.</summary>
    [Fact]
    public async Task To_MissingPath_And_ExecutorsWithoutFromOrTo()
    {
        Assert.Contains("missing path", new Router().From("test/missing-path").To("chain").End().Err!.Message);
        Assert.Null(new Router().From("test/missing-path").To("chain:abc").End().Err);
        var ex = new Exchange(new Fake("{}"u8.ToArray()), new Fake());
        Assert.True(ExecutorFactory.Default.TryNew("chain", out var chain));
        await chain.ExecuteAsync(Context.Background, new Router().From("/x").End(), ex);
        Assert.True(ExecutorFactory.Default.TryNew("component", out var component));
        await component.ExecuteAsync(Context.Background, new Router(), ex);
        Assert.Null(ex.Out.Error);
        Assert.False(ExecutorFactory.Default.TryNew("nope", out _));
    }

    /// <summary>Go TestScopedMessageDelegation / HeaderModifierPassThrough / HeaderFallback: message and error are scope-local, IO goes to the wrapped message.</summary>
    [Fact]
    public void ScopedMessage_Delegation()
    {
        var inner = new Fake("orig"u8.ToArray(), "/from");
        var local = T.Msg("M", "scoped-data");
        var scoped = new ScopedMessage(inner, local);
        Assert.Same(inner, scoped.Inner);
        Assert.Equal("scoped-data", scoped.GetMsg()!.GetData());
        scoped.SetMsg(T.Msg("M", "next"));
        Assert.Equal("next", scoped.GetMsg()!.GetData());
        Assert.Equal("orig", inner.GetMsg()!.GetData()); // the wrapped message keeps its own msg
        Assert.Equal("orig", Encoding.UTF8.GetString(scoped.Body()));
        scoped.SetBody("written"u8.ToArray());
        Assert.Equal("written", inner.Text);
        Assert.Equal(("/from", ""), (scoped.From(), scoped.GetParam("k")));
        scoped.SetStatusCode(201);
        Assert.Equal(201, inner.Status);
        Assert.Null(scoped.Error);
        scoped.Error = new RuleGoException("boom");
        Assert.Equal("boom", scoped.Error.Message);
        Assert.Null(inner.Error);
        scoped.SetHeader("Content-Type", "text/event-stream");
        scoped.AddHeader("X-Test", "a");
        scoped.AddHeader("X-Test", "b");
        Assert.Equal("text/event-stream", inner.GetHeader("Content-Type"));
        Assert.Equal("a", scoped.GetHeader("X-Test"));
        Assert.Contains(scoped.Headers(), h => h.Key == "X-Test");
        scoped.DelHeader("Content-Type");
        Assert.Equal("", inner.GetHeader("Content-Type"));
        scoped.Flush(); // MessageBase.Flush is a no-op
    }

    [Fact]
    public async Task Flow_InterceptorsProcessesComponentAndChainTargets()
    {
        var ep = new Echo();
        ep.Init(T.Config(), []);
        var steps = new List<string>();
        ep.AddInterceptors((_, _) => { steps.Add("int"); return true; });
        T.New("core_chain", T.Chain("core_chain", [T.Js("s", "msg.ok=true;return {'msg':msg,'metadata':metadata,'msgType':msgType};")], []));
        var r = new Router().From("/a").Transform((_, _) => { steps.Add("from"); return true; }).To("chain:${target}").Wait().Process((_, e) => { steps.Add("to"); e.Out.SetBody(e.Out.GetMsg()!.GetBytes()); return true; }).End();
        var i = new Fake("""{"a":1}"""u8.ToArray());
        i.GetMsg()!.Metadata.PutValue("target", "core_chain");
        i.GetMsg()!.DataType = DataTypes.Json;
        var o = new Fake();
        await ep.Send(r, new(i, o));
        Assert.Equal(["int", "from", "to"], steps);
        Assert.Equal("""{"a":1,"ok":true}""", o.Text);

        o = new Fake();
        var comp = new Router().From("/b").To("component:jsTransform", new Configuration { ["jsScript"] = "return {'msg':{'c':1},'metadata':metadata,'msgType':msgType};" }).Wait().Process((_, e) => { e.Out.SetBody(e.Out.GetMsg()!.GetBytes()); return true; }).End();
        await ep.Send(comp, new(new Fake("{}"u8.ToArray()), o));
        Assert.Equal("""{"c":1}""", o.Text);

        Exception? err = null;
        var missing = new Router().From("/c").To("chain:nope").Process((_, e) => { err = e.Out.Error; return true; }).End();
        await ep.Send(missing, new(new Fake("{}"u8.ToArray()), new Fake()));
        Assert.Contains("not found", err!.Message);
        // An interceptor or From step returning false stops the flow.
        steps.Clear();
        var stopped = new Router().From("/d").Transform((_, _) => { steps.Add("from"); return false; }).Transform((_, _) => { steps.Add("never"); return true; }).To("chain:core_chain").Process((_, _) => { steps.Add("to"); return true; }).End();
        await ep.Send(stopped, new(new Fake("{}"u8.ToArray()), new Fake()));
        Assert.Equal(["int", "from"], steps);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await ep.OnMsgAsync(null!, null!));
        Assert.Equal(("/a", "chain:${target}"), (r.FromPath, r.FromFlow!.ToFlow!.Path is { } p && p.StartsWith("chain:") ? p : "chain:" + r.FromFlow.ToFlow.Path));
        T.Del("core_chain");
    }

    // ---- dynamic endpoint ----
    static EndpointCoreTests() => EndpointRegistry.Default.Register(new Echo());
    private static EndpointDsl Def(string id, params (string Id, string Path)[] routers) => new() { Id = id, Type = "endpoint/echo-test", Routers = [.. routers.Select(r => new RouterDsl { Id = r.Id, From = new() { Path = r.Path }, To = new() { Path = "chain:x" } })] };
    private static Echo Target(DynamicEndpoint e) => (Echo)e.Target!;

    [Fact]
    public void Dynamic_ErrorsAndRouterDefs()
    {
        Assert.Equal("def cannot be nil", Assert.ThrowsAny<RuleGoException>(() => DynamicEndpoint.FromDsl("")).Message);
        Assert.ThrowsAny<RuleGoException>(() => DynamicEndpoint.FromDsl("{invalid json"));
        var bad = Def("bad");
        bad.Processors = ["noSuchProcessor"];
        Assert.Equal("processor not found: noSuchProcessor", Assert.ThrowsAny<RuleGoException>(() => DynamicEndpoint.FromDef(bad)).Message);
        var ep = DynamicEndpoint.FromDef(Def("ok"));
        Assert.Equal("processor not found: noIn", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouterFromDef(new() { Id = "x", From = new() { Path = "/t", Processors = ["noIn"] } })).Message);
        Assert.Equal("processor not found: noOut", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouterFromDef(new() { Id = "x", From = new() { Path = "/t" }, To = new() { Path = "chain:x", Processors = ["noOut"] } })).Message);
        Assert.Equal("r", ep.AddRouterFromDef(new() { Id = "r", From = new() { Path = "/ok", Processors = ["setJsonDataType"] }, To = new() { Path = "chain:x", Processors = ["responseToBody"], Wait = true } }));
        Assert.Single(ep.Definition.Routers!);
        Assert.True(Target(ep).RouterStorage["r"].FromFlow!.ToFlow!.IsWait);
        ep.RemoveRouter("r");
        Assert.Empty(ep.Definition.Routers!);
        Assert.Equal(new RuleNodeId("ok", ComponentType.Endpoint), ep.GetNodeId());
        Assert.Equal("endpoint not initialized", Assert.ThrowsAny<RuleGoException>(() => new DynamicEndpoint().ApplyRouters()).Message);
        new DynamicEndpoint().Destroy();
        ep.Destroy();
    }

    [Fact]
    public void Dynamic_ReloadDiffsRouters_RestartsOnConfigChange_Deferred()
    {
        var ep = DynamicEndpoint.FromDef(Def("d", ("keep", "/keep"), ("modify", "/old"), ("remove", "/remove")));
        var target = Target(ep);
        var keep = target.RouterStorage["keep"];
        ep.ReloadFromDef(Def("d", ("keep", "/keep"), ("modify", "/new"), ("added", "/added")));
        Assert.Same(target, Target(ep));
        Assert.Same(keep, target.RouterStorage["keep"]);
        Assert.Equal(["added", "keep", "modify"], target.RouterStorage.Keys.Order());
        Assert.Equal("/new", target.RouterStorage["modify"].FromPath);
        ep.Reload("");
        ep.AddOrReloadRouter("""{"id":"r10","from":{"path":"/r10"},"to":{"path":"chain:x"}}""");
        Assert.Contains("r10", target.RouterStorage.Keys);
        Assert.ThrowsAny<RuleGoException>(() => ep.AddOrReloadRouter("{bad"));
        var changed = Def("d", ("keep", "/keep"));
        changed.Configuration = new() { ["k"] = "v2" };
        ep.ReloadFromDef(changed);
        Assert.NotSame(target, Target(ep));
        Assert.Equal(["keep"], Target(ep).RouterStorage.Keys);

        var deferred = DynamicEndpoint.FromDef(Def("df", ("r1", "/t")), e => e.DeferredRouters = true);
        Assert.Empty(Target(deferred).RouterStorage);
        deferred.ApplyRouters();
        Assert.Single(Target(deferred).RouterStorage);
        var d2 = Def("df", ("r1", "/t"));
        d2.Configuration = new() { ["k"] = "v2" };
        deferred.ReloadFromDef(d2);
        Assert.Single(Target(deferred).RouterStorage); // a restart keeps the applied routers
        deferred.Destroy();
    }

    /// <summary>Go TestDynamicEndpoint: testdata/endpoint/http_01.json serving testdata/rule/filter_node.json over HTTP.</summary>
    [Fact]
    public async Task Dynamic_FromTestdataDsl_RoundTripAndServe()
    {
        var port = Net.Port();
        var dsl = File.ReadAllText(T.Data("endpoint/http_01.json")).Replace("9090", port.ToString());
        var chain = T.New("test01_" + port, T.Rule("filter_node.json"));
        var ep = DynamicEndpoint.FromDsl(dsl.Replace("\"${chainId}\"", $"\"{chain.Id}\""), e => e.Config = T.Pooled());
        await ep.StartAsync();
        ConcurrentQueue<string> info = new();
        ep.AddInterceptors((r, _) => { info.Enqueue(Str.ToString(r.Definition?.AdditionalInfo?["aa"])); return true; });
        var def = GoJson.Deserialize<EndpointDsl>(dsl.Replace("\"${chainId}\"", $"\"{chain.Id}\""));
        Assert.Equal(GoJson.Serialize(def), ep.Dsl());
        Assert.Equal(GoJson.Serialize(def), GoJson.Serialize(ep.Definition));
        using var http = new HttpClient();
        using var res = await http.PostAsync($"http://127.0.0.1:{port}/api/v1/test/{chain.Id}", new StringContent("""{"name":"lala","temperature":60}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("aa", info.Single());
        ep.Destroy();
        T.Del(chain.Id);
    }

    /// <summary>Go TestDynamicEndpointAccessors, TestNewEndpointConfigInjection and TestNeedRestart (type and processor changes).</summary>
    [Fact]
    public void Dynamic_Accessors_ConfigInjection_RestartTriggers()
    {
        var blank = new DynamicEndpoint();
        Assert.Equal("endpoint not initialized", Assert.ThrowsAny<RuleGoException>(blank.ApplyRouters).Message);
        Assert.Equal("endpoint not initialized", Assert.ThrowsAny<RuleGoException>(() => blank.AddRouter(new Router().From("/x").End())).Message);
        Assert.Null(blank.Target);
        Assert.Null(blank.RuleChain);
        blank.SetId("custom_id");
        Assert.Equal(("custom_id", false), (blank.Id, blank.IsDebugMode));
        Assert.Equal(new RuleNodeId("custom_id", ComponentType.Endpoint), blank.GetNodeId());
        Assert.Null(blank.GetNodeById(new("any")));
        var cfg = T.Config();
        blank.Config = cfg;
        Assert.Same(cfg, blank.Config);

        // The rule chain definition, the endpoint's own DSL and the chain context reach the component configuration.
        var engine = T.New(T.Id(), T.Chain("inj", [T.Js("s1")], []));
        var dsl = engine.Dsl();
        Assert.NotNull(dsl);
        var chainDef = GoJson.Deserialize<RuleChain>(dsl);
        Echo.Captured = null;
        var ep = DynamicEndpoint.FromDef(Def("inj"), e => { var d = (DynamicEndpoint)e; d.RuleChain = chainDef; d.ChainCtx = engine.RootRuleChainCtx; });
        Assert.Same(chainDef, Echo.Captured![Keys.RuleChainDefinition]);
        Assert.Equal("inj", ((EndpointDsl)Echo.Captured[Keys.SelfDefinition]!).Id);
        Assert.Same(engine.RootRuleChainCtx, Echo.Captured[Keys.ChainCtx]);
        Assert.Same(chainDef, Echo.ChainDef(Echo.Captured));

        // Changing the processors or the type recreates the endpoint; an identical definition does not.
        var target = ep.Target;
        ep.ReloadFromDef(Def("inj"));
        Assert.Same(target, ep.Target);
        var withProc = Def("inj");
        withProc.Processors = ["headersToMetadata"];
        ep.ReloadFromDef(withProc);
        Assert.NotSame(target, ep.Target);
        var rest = new EndpointDsl { Id = "inj", Type = RuleGo.Endpoints.Rest.RestEndpoint.TypeName, Configuration = new() { ["server"] = $"127.0.0.1:{Net.Port()}" } };
        ep.ReloadFromDef(rest);
        Assert.IsType<RuleGo.Endpoints.Rest.RestEndpoint>(ep.Target);
        ep.Destroy();
        T.Del(engine.Id);
    }

    [Fact]
    public async Task Dynamic_StartRetry_And_Pool()
    {
        var (i, m) = (DynamicEndpoint.StartRetryInterval, DynamicEndpoint.StartRetryMaxInterval);
        (DynamicEndpoint.StartRetryInterval, DynamicEndpoint.StartRetryMaxInterval) = (TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(15));
        try
        {
            (Echo.Starts, Echo.FailFirst) = (0, 3);
            var ep = DynamicEndpoint.FromDef(Def("flaky"));
            await ep.StartAsync();
            Assert.Equal(NodeStatus.Reconnecting, ep.ConnectionStatus().Status);
            await T.Until(() => ep.ConnectionStatus().Status == NodeStatus.Connected);
            ep.Destroy();
            ep.Destroy();
            (Echo.Starts, Echo.FailFirst) = (0, int.MaxValue);
            var dead = DynamicEndpoint.FromDef(Def("dead"));
            await dead.StartAsync();
            await T.Until(() => Echo.Starts >= 4);
            dead.Destroy();
            var n = Echo.Starts;
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.True(Echo.Starts <= n + 1);
            Assert.NotEqual(NodeStatus.Reconnecting, dead.ConnectionStatus().Status);
        }
        finally { (DynamicEndpoint.StartRetryInterval, DynamicEndpoint.StartRetryMaxInterval) = (i, m); Echo.FailFirst = 0; }

        var pool = new EndpointPool();
        var all = new IDynamicEndpoint[20];
        Parallel.For(0, 20, k => all[k] = pool.New("same", GoJson.Serialize(Def("same"))));
        Assert.All(all, x => Assert.Same(all[0], x));
        Assert.Same(all[0], pool.Get("same"));
        pool.Reload();
        pool.Del("same");
        Assert.Null(pool.Get("same"));
        pool.Stop();
        Assert.ThrowsAny<RuleGoException>(() => EndpointRegistry.Default.New("endpoint/none", T.Config()));
        foreach (var alias in (string[])["http", "rest", "ws", "websocket", "mqtt", "net", "tcp", "schedule"]) Assert.NotNull(EndpointRegistry.Default.New(alias, T.Config(c => c.Logger = null), new() { ["server"] = "127.0.0.1:1" }));
    }

    // ---- sessions ----
    private sealed class Sender(bool fail = false) : ISender, IDisposable
    {
        public int Sent; public bool Disposed;
        public void Send(byte[] d) { if (fail) throw new IOException(); Sent++; }
        public void Dispose() => Disposed = true;
    }

    private sealed class PlainSender : ISender { public List<string> Got = []; public void Send(byte[] d) => Got.Add(Encoding.UTF8.GetString(d)); }

    /// <summary>Go TestDefaultSessionRegistry_AddRemoveLookup, TestSessionSetKey, TestSweep_KeepsActive/_MixedAges/_NonCloserSender,
    /// TestSession_TouchUpdatesLastSeen, TestSessionKeyExtractionFlow and TestSessionKeyExtractionMultiCandidateFlow.</summary>
    [Fact]
    public async Task SessionRegistry_ExactKeys_SetKey_SweepAges_ExtractionFlow()
    {
        var r = new SessionRegistry();
        r.Add(new Session("192.168.1.10:1000", new PlainSender()));
        r.Add(new Session("192.168.1.11:2000", new PlainSender()));
        r.Add(new Session("DEV_001", new PlainSender()));
        Assert.Equal(("DEV_001", "192.168.1.10:1000"), (r.Lookup("DEV_001").Single().Key, r.Lookup("192.168.1.10:1000").Single().Key));
        Assert.Empty(r.Lookup("192.168.1.10")); // a bare IP does not match host:port keys
        Assert.Equal((3, 3, 0), (r.Lookup("*").Count, r.Lookup("").Count, r.Lookup("nope").Count));
        r.Remove("DEV_001");
        Assert.Empty(r.Lookup("DEV_001"));

        var s = new Session("1.2.3.4:5", new PlainSender());
        Assert.Equal(("1.2.3.4:5", false), (s.Key, s.IsResolved));
        s.SetKey("K");
        Assert.Equal(("K", true), (s.Key, s.IsResolved));
        s.SetKey("");
        Assert.Equal(("K", true), (s.Key, s.IsResolved));
        var before = s.LastSeen;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        s.Touch();
        Assert.True(s.LastSeen > before);

        // Sweep: fresh sessions stay; old ones go, whether or not the sender is disposable.
        var ages = new SessionRegistry();
        var (old, fresh) = (new Session("old", new PlainSender()), new Session("fresh", new PlainSender()));
        ages.Add(old);
        ages.Add(fresh);
        Assert.Equal(0, ages.Sweep(DateTime.UtcNow, TimeSpan.FromMinutes(1)));
        old.TouchAt(DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(1, ages.Sweep(DateTime.UtcNow, TimeSpan.FromMinutes(1)));
        Assert.Equal("fresh", ages.Lookup("*").Single().Key);

        // End to end without sockets: the first frame resolves the key, later frames skip extraction, pushes reach the device.
        var reg = new SessionRegistry();
        var dev = new PlainSender();
        var conn = new Session("10.0.0.1:4000", dev);
        reg.Add(conn);
        reg.Add(new Session("10.0.0.2:4000", new PlainSender()));
        var resolver = new SessionKeyResolver("${msg.deviceId}");
        Assert.False(conn.IsResolved);
        var key = resolver.Resolve(T.Msg("T", "{}"), """{"deviceId":"DEV_001"}"""u8.ToArray());
        Assert.Equal("DEV_001", key);
        reg.Rekey(conn, key);
        Assert.True(conn.IsResolved);
        Assert.Same(conn, reg.Lookup("DEV_001").Single());
        Assert.Empty(reg.Lookup("10.0.0.1:4000"));
        Assert.Equal((1, 0), reg.Send("DEV_001", "HELLO_DEVICE"u8.ToArray()));
        Assert.Equal((2, 0), reg.Send("*", "ALL"u8.ToArray()));
        Assert.Equal(["HELLO_DEVICE", "ALL"], dev.Got);
        reg.Remove(conn.Key); // disconnect
        Assert.Empty(reg.Lookup("DEV_001"));

        // A private hex protocol: the JSON candidate misses, the byte-slice candidate finds the serial.
        var multi = new SessionKeyResolver(new[] { "${msg.sn}", "${data[2:8]}" });
        var hexConn = new Session("10.0.0.3:1", new PlainSender());
        reg.Add(hexConn);
        reg.Rekey(hexConn, multi.Resolve(T.Msg("T", "{}"), "\u0001\u0002SN0001\u0003"u8.ToArray()));
        Assert.Single(reg.Lookup("SN0001"));
    }

    [Fact]
    public async Task SessionRegistry_Dispose_StopsSweeping()
    {
        var r = new SessionRegistry();
        using (r) r.StartSweeping(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
        var stale = new Session("stale", new Sender());
        stale.TouchAt(DateTime.UtcNow.AddHours(-1));
        r.Add(stale);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(1, r.Count);
        r.Dispose();
    }

    [Fact]
    public async Task SessionRegistry_All()
    {
        var r = new SessionRegistry();
        var (a, b) = (new Session("a", new Sender()), new Session("b", new Sender(fail: true)));
        r.Add(a);
        r.Add(b);
        r.Add(null);
        Assert.Equal((2, 2, 1, 0), (r.Lookup("").Count, r.Lookup("*").Count, r.Lookup("a").Count, r.Lookup("x").Count));
        Assert.Equal((1, 1), r.Send("*", []));
        r.Rekey(a, "dev");
        Assert.True(a.IsResolved && r.Lookup("a").Count == 0 && r.Lookup("dev").Count == 1);
        r.Rekey(a, "dev");
        r.Rekey(a, "");
        Assert.Equal(2, r.Count);
        a.TouchAt(DateTime.UtcNow.AddHours(-1));
        Assert.Equal(1, r.Sweep(DateTime.UtcNow, TimeSpan.FromMinutes(1)));
        Assert.True(((Sender)a.Sender).Disposed && r.Lookup("dev").Count == 0 && r.Lookup("b").Count == 1);
        b.TouchAt(DateTime.UtcNow.AddHours(-1));
        r.StartSweeping(TimeSpan.Zero, TimeSpan.Zero);
        r.StartSweeping(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(20));
        await T.Until(() => r.Count == 0);
        r.StopSweeping();
        r.StopSweeping();
        r.Add(a);
        r.Remove("dev");
        Assert.Equal(0, r.Count);
        r.Add(b);
        r.Clear();
        Assert.Equal(0, r.Count);
    }

    [Theory]
    [InlineData("${msg.deviceId}", """{"deviceId":"D1"}""", "D1")]
    [InlineData("${msg.a.b}", """{"a":{"b":7}}""", "7")]
    [InlineData("${msg.none}", "{}", "")]
    [InlineData("${metadata.remoteAddr}", "x", "1.2.3.4")]
    [InlineData("${data[0:4]}", "ABCDEFG", "ABCD")]
    [InlineData("${hex(data[0:2])}", "AB", "4142")]
    [InlineData("${reFind(\"ID=(\\\\w+)\", data)}", "x ID=abc y", "abc")]
    [InlineData("${reFind(\"\\\\d+\", data)}", "x 42", "42")]
    [InlineData("${reFind(\"(\", data)}", "x", "")]
    public void SessionKeyResolver_Expressions(string cfg, string data, string expected)
    {
        var msg = RuleMsg.FromBytes(0, "T", DataTypes.Text, T.Md(("remoteAddr", "1.2.3.4")), Encoding.UTF8.GetBytes(data));
        Assert.Equal(expected, new SessionKeyResolver(cfg).Resolve(msg, Encoding.UTF8.GetBytes(data)));
    }

    [Fact]
    public void SessionKeyResolver_Candidates()
    {
        var msg = T.Msg("T", """{"b":"B"}""");
        var d = msg.GetBytes();
        Assert.Equal("B", new SessionKeyResolver(new List<object?> { "${msg.a}", "${((}", "${msg.b}" }).Resolve(msg, d));
        Assert.Equal("", new SessionKeyResolver(null).Resolve(msg, d));
        Assert.Equal("", new SessionKeyResolver("").Resolve(msg, d));
        Assert.Equal("B", new SessionKeyResolver(new[] { "${msg.b}" }).Resolve(msg, d));
        // Go TestResolveInterfaceSliceConfig / TestToStringSlice: non-string items are ignored; other config types mean no candidates.
        Assert.Equal("B", new SessionKeyResolver(new List<object?> { 42, "${msg.b}" }).Resolve(msg, d));
        Assert.Equal("", new SessionKeyResolver(42).Resolve(msg, d));
        // Go TestResolveMultiCandidateFallback: a JSON miss falls through to a byte slice of the frame.
        var multi = new SessionKeyResolver(new[] { "${msg.deviceId}", "${data[4:10]}" });
        Assert.Equal("JSON_DEV", multi.Resolve(T.Msg("T", """{"deviceId":"JSON_DEV"}"""), []));
        Assert.Equal("HEXDEV", multi.Resolve(T.Msg("T", """{"x":1}"""), "XXXXHEXDEV_"u8.ToArray()));
        // Go TestResolveMsgFallsBackToRawData: ${msg} on a non-JSON message is the message data itself.
        Assert.Equal("RAWBODY", new SessionKeyResolver("${msg}").Resolve(RuleMsg.New(0, "", DataTypes.Text, new Metadata(), "RAWBODY"), "not json at all"u8.ToArray()));
        // Go TestResolveReuseAcrossCalls: one compiled resolver serves repeated calls.
        var reuse = new SessionKeyResolver("${reFind(\"DEV_[0-9]+\", data)}");
        for (var i = 0; i < 3; i++) Assert.Equal("DEV_001", reuse.Resolve(msg, "DEV_001"u8.ToArray()));
    }
}
