using System.Net.Sockets;
using System.Net.WebSockets;
using RuleGo.Components.Action;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Net;
using RuleGo.Endpoints.Rest;
namespace RuleGo.Tests.Engine;

public sealed class SamplePlugin : IPluginRegistry
{
    private sealed class Node : NodeBase { public override string Type => "test/plugin"; public override INode New() => new Node(); protected override void OnMsg(IRuleContext ctx, RuleMsg msg) => ctx.TellSuccess(msg); }
    public void Init() { }
    public IReadOnlyList<INode> Components() => [new Node()];
}

/// <summary>Ported from dynamic_node, parser, node, node_output_cache, plugin, builtin/aspect and test/integration.</summary>
public class IntegrationTests
{
    private static Config Cfg(Action<Config>? f = null) => T.Config(c => { c.Logger = null; f?.Invoke(c); });

    // ---- validator ----
    private static RuleChain Def(bool root, string[] nodes, params (string, string)[] edges) => new()
    {
        Info = new() { Id = "c", Root = root },
        Metadata = new() { Nodes = [.. nodes.Select(n => new RuleNode { Id = n, Type = "jsFilter" })], Connections = [.. edges.Select(e => new NodeConnection { FromId = e.Item1, ToId = e.Item2, Type = "Success" })] },
    };

    [Fact]
    public void Validator_Cycles_SubChainEndpoints_CustomRules()
    {
        var v = new ValidatorAspect();
        Assert.Equal(10, v.Order);
        Assert.IsType<ValidatorAspect>(v.New());
        v.OnChainBeforeInit(Cfg(), Def(true, ["s1"], ("s1", "missing"))); // a connection to a missing target is ignored
        v.OnChainBeforeInit(Cfg(), Def(true, ["s1_1", "s1_2", "s2", "s3"], ("s1_1", "s2"), ("s1_2", "s2"), ("s2", "s3")));
        v.OnChainBeforeInit(Cfg(), Def(true, []));
        v.OnChainBeforeInit(Cfg(), Def(true, ["s1"], ("s1", "missing")));
        foreach (var cyclic in (RuleChain[])[Def(true, ["a", "b", "c"], ("a", "b"), ("b", "c"), ("c", "a")), Def(true, ["a"], ("a", "a")), Def(true, ["a", "b", "c"], ("a", "b"), ("b", "a"), ("b", "c"))])
        {
            Assert.ThrowsAny<RuleGoException>(() => v.OnChainBeforeInit(Cfg(), cyclic));
            v.OnChainBeforeInit(Cfg(c => c.AllowCycle = true), cyclic);
        }
        var withEndpoint = Def(false, ["a"]);
        withEndpoint.Metadata.Endpoints = [new() { Id = "ep" }];
        Assert.ThrowsAny<RuleGoException>(() => v.OnChainBeforeInit(Cfg(), withEndpoint));
        withEndpoint.Info.Root = true;
        v.OnChainBeforeInit(Cfg(), withEndpoint);
        var rules = new ValidationRules();
        var n = rules.Rules.Length;
        Assert.True(n >= 2);
        Action<Config, RuleChain> custom = (_, _) => throw new RuleGoException("custom rule failed");
        rules.AddRule(custom);
        Assert.Equal("custom rule failed", Assert.ThrowsAny<RuleGoException>(() => { rules.Rules[n](Cfg(), Def(true, [])); }).Message);
    }

    // ---- parser, node ----
    [Fact]
    public async Task Parser_RoundTripAndErrors()
    {
        var p = new JsonParser();
        var text = T.Rule("filter_node.json");
        var def = p.DecodeRuleChain(text);
        Assert.Equal(GoJson.Serialize(p.DecodeRuleChain(p.EncodeRuleChain(def))), GoJson.Serialize(def));
        Assert.ThrowsAny<RuleGoException>(() => p.DecodeRuleChain("{"));
        Assert.ThrowsAny<RuleGoException>(() => p.DecodeRuleNode("{"));
        var node = p.DecodeRuleNode("""{"id":"s2","type":"log","name":"n","debugMode":true,"configuration":{"jsScript":"return 'x';"}}""");
        Assert.Equal("""{"id":"s2","type":"log","name":"n","debugMode":true,"configuration":{"jsScript":"return 'x';"}}""", GoJson.Serialize(GoJson.Deserialize<RuleNode>(p.EncodeRuleNode(node))));

        var e = T.New(T.Id(), T.Chain("n", ["""{"id":"s1","type":"log"}""", """{"id":"bad","type":"comment"}"""], []), Cfg());
        var ctx = (RuleNodeCtx)e.RootRuleChainCtx!.GetNodeById(new("s1"))!;
        Assert.ThrowsAny<RuleGoException>(() => ctx.ReloadSelf("{"));
        Assert.ThrowsAny<RuleGoException>(() => ctx.ReloadSelf("""{"id":"s1","type":"notFound"}"""));
        ctx.ReloadSelf("""{"id":"s1","type":"jsFilter","configuration":{"jsScript":"return true;"}}""");
        Assert.Equal("True", (await T.Run(e, T.Msg("M", "{}"), Options.StartNode("s1"))).Relation);
        // Readers stay consistent while the node is reloaded.
        using var cts = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() => { while (!cts.IsCancellationRequested) { Assert.Equal("s1", ctx.GetNodeId().Id); Assert.NotNull(ctx.Config); Assert.False(ctx.IsDebugMode); Assert.Contains("\"s1\"", ctx.Dsl()); } })).ToArray();
        for (var i = 0; i < 50; i++) ctx.ReloadSelf($$"""{"id":"s1","type":"log","name":"v{{i}}"}""");
        await cts.CancelAsync();
        await Task.WhenAll(readers);
        T.Del(e.Id);
    }

    [Fact]
    public void ProcessVariables()
    {
        var c = Cfg();
        var def = GoJson.Deserialize<RuleChain>("""{"ruleChain":{"id":"t","configuration":{"vars":{"ip":"127.0.0.1"}}}}""")!;
        Assert.Equal("${global.name}", DslUtil.ProcessVariables(c, def, new() { ["name"] = "${global.name}" })["name"]);
        c.Properties["name"] = "lala";
        var r = DslUtil.ProcessVariables(c, def, new() { ["name"] = "${global.name}", ["ip"] = "${vars.ip}", ["age"] = 18 });
        Assert.Equal(("lala", "127.0.0.1", 18), (r["name"], r["ip"], r["age"]));
    }

    // ---- dynamic node, plugin ----
    private const string Fahrenheit = """
        {"ruleChain":{"id":"fahrenheit","name":"华氏温度转换","additionalInfo":{"relationTypes":"Success,Failure","description":"d","inputSchema":{"type":"object","properties":{"appKey":{"type":"string"}},"required":["appKey"]}}},
         "metadata":{"nodes":[{"id":"s2","type":"jsTransform","configuration":{"jsScript":"var m={'appKey':'${vars.appKey}','temperature': msg.temperature*(9/5)+32};return {'msg':m,'metadata':metadata,'msgType':msgType};"}}]}}
        """;

    [Fact]
    public async Task DynamicNode()
    {
        var reg = new RuleComponentRegistry();
        foreach (var n in RuleComponentRegistry.Default.GetComponents().Values) reg.Register(n);
        reg.Register(new DynamicNode("fahrenheit", Fahrenheit));
        reg.Register(new DynamicNode("empty", ""));
        var config = Cfg(c => c.ComponentsRegistry = reg);
        string Node(string id, string key) => $$$"""{"id":"{{{id}}}","type":"fahrenheit","configuration":{"appKey":"{{{key}}}"}}""";
        var e = new RuleEngine(T.Id(), T.Chain("d", [Node("a", "123456"), Node("b", "789012")], []), Options.WithConfig(config));
        Assert.Equal("""{"appKey":"123456","temperature":140}""", (await T.Run(e, T.Msg("M", """{"temperature":60}"""), Options.StartNode("a"))).Msg.GetData());
        Assert.Equal("""{"appKey":"789012","temperature":140}""", (await T.Run(e, T.Msg("M", """{"temperature":60}"""), Options.StartNode("b"))).Msg.GetData());
        await e.StopAsync();
        Assert.ThrowsAny<RuleGoException>(() => new RuleEngine(T.Id(), T.Chain("d", ["""{"id":"a","type":"empty"}"""], []), Options.WithConfig(config)));
        var form = reg.GetComponentForms().GetComponent("fahrenheit")!;
        Assert.Equal(("华氏温度转换", "d", "appKey", true), (form.Label, form.Desc, form.Fields!.Single().Name, form.Fields!.Single().Required));
    }

    [Fact]
    public void Plugin()
    {
        var reg = new RuleComponentRegistry();
        reg.RegisterPlugin("p", typeof(SamplePlugin).Assembly.Location);
        Assert.Equal("test/plugin", reg.NewNode("test/plugin").Type);
        Assert.ThrowsAny<RuleGoException>(() => reg.RegisterPlugin("again", typeof(SamplePlugin).Assembly.Location));
        reg.Unregister("p");
        Assert.ThrowsAny<RuleGoException>(() => reg.NewNode("test/plugin"));
        Assert.ThrowsAny<RuleGoException>(() => reg.RegisterPlugin("x", "/no/such.dll"));
    }

    // ---- node output cache ----
    [Fact]
    public async Task CrossNodeAccess()
    {
        FunctionsNode.Functions.Register("xProcess", (c, m) => { m.Type = "PROCESSED"; m.SetData($"{{\"processed\":true,\"original\":{m.GetData()}}}"); c.TellSuccess(m); });
        var e = T.New(T.Id(), T.Chain("x", [
            T.Js("config_node", "metadata['fn']='xProcess';msg['nodeType']='config';return {'msg':msg,'metadata':metadata,'msgType':msgType};"),
            T.Js("wipe", "return {'msg':{},'metadata':{},'msgType':msgType};"),
            """{"id":"dyn","type":"functions","configuration":{"functionName":"${config_node.metadata.fn}","param":"${config_node.data}"}}""",
            """{"id":"tpl","type":"text/template","configuration":{"template":"{{.msg.processed}}"}}"""],
            T.Success(("config_node", "wipe"), ("wipe", "dyn"))), Cfg());
        var r = await T.Run(e, T.Msg("M", """{"input":"x"}"""));
        Assert.Equal(("Success", "PROCESSED"), (r.Relation, r.Msg.Type));
        Assert.Contains("\"nodeType\":\"config\"", r.Msg.GetData());
        // Outputs belong to one message: concurrent messages never see each other's.
        var all = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => T.Run(e, T.Msg("M", "{\"input\":" + i + "}"))));
        for (var i = 0; i < 100; i++) Assert.Contains($"\"input\":{i}", all[i].Msg.GetData());
        T.Del(e.Id);

        var cache = new NodeOutputCache();
        cache.StoreNodeOutput("n", T.Msg("M", "{}"));
        Assert.False(cache.HasOutputs);
        cache.AddCacheableNode("n");
        cache.StoreNodeOutput("n", T.Msg("M", "{}"));
        Assert.True(cache.HasOutputs && cache.GetNodeRuleMsg("n") is not null);
        cache.Clear();
        Assert.False(cache.HasOutputs);
    }

    // ---- endpoints inside chains ----
    [Fact]
    public async Task Chain_NetEndpoint_VarsProcessed_HotReload()
    {
        var port = Endpoints.Net.Port();
        string Dsl(string reply) => $$$"""
            {"ruleChain":{"id":"it_net","root":true,"configuration":{"vars":{"port":"{{{port}}}","path":".*"} } },"metadata":{
              "endpoints":[{"id":"ep","type":"endpoint/net","configuration":{"server":"127.0.0.1:${vars.port}","encode":"json"},
                "routers":[{"id":"r","from":{"path":"${vars.path}"},"to":{"path":"it_net:a","wait":true,"processors":["responseToBody"]}}]}],
              "nodes":[{"id":"a","type":"jsTransform","configuration":{"jsScript":"return {'msg':{'r':'{{{reply}}}','in':msg},'metadata':metadata,'msgType':msgType,'dataType':'JSON'};"}}],"connections":[]}}
            """;
        var e = T.New("it_net", Dsl("v1"), Cfg());
        async Task<string> Ask(int timeout = 5000)
        {
            using var c = await Endpoints.Net.Dial(port);
            c.Send("{\"x\":1}\n"u8);
            return await Endpoints.Net.Read(c, timeout);
        }
        Assert.Equal("{\"in\":{\"x\":1},\"r\":\"v1\"}\n", Canon(await Ask()));
        Assert.True(e.RootRuleChainCtx!.Resources.TryLookup("ep", out var res) && res is NetEndpoint);
        e.ReloadSelf(Dsl("v2"));
        Assert.Contains("v2", await Ask());
        Assert.True(e.RootRuleChainCtx.Resources.TryLookup("ep", out _));
        var old = port;
        port = Endpoints.Net.Port();
        e.ReloadSelf(Dsl("v3"));
        Assert.Contains("v3", await Ask());
        await Assert.ThrowsAnyAsync<SocketException>(() => Endpoints.Net.Dial(old));
        T.Del("it_net");
        await T.Until(() => { try { Endpoints.Net.Dial(port).GetAwaiter().GetResult().Dispose(); return false; } catch (SocketException) { return true; } });
        static string Canon(string s) => GoJson.Serialize(new Dict(((Dict)GoJson.Parse(s)!).OrderBy(p => p.Key, StringComparer.Ordinal))) + "\n";
    }

    [Theory]
    [InlineData("net")]
    [InlineData("ws")]
    public async Task Chain_ScheduledPush_SurvivesReload(string type)
    {
        var port = Endpoints.Net.Port();
        var id = "it_sched_" + type;
        var dsl = $$$"""
            {"ruleChain":{"id":"{{{id}}}","root":true},"metadata":{"endpoints":[
               {"id":"srv","type":"endpoint/{{{type}}}","configuration":{"server":"127.0.0.1:{{{port}}}"},"routers":[{"id":"w","from":{"path":"{{{(type == "ws" ? "/web" : "")}}}"},"to":{"path":"{{{id}}}:nop"}}]},
               {"id":"sched","type":"endpoint/schedule","routers":[{"id":"s","params":["{}","JSON"],"from":{"path":"*/1 * * * * *"},"to":{"path":"{{{id}}}:build"}}]}],
              "nodes":[{"id":"build","type":"jsTransform","configuration":{"jsScript":"return {msg:'tick',metadata:metadata,msgType:msgType};"}},
                       {"id":"push","type":"{{{type}}}","configuration":{"server":"ref://srv","target":"*"}},{"id":"nop","type":"comment"}],
              "connections":[{"fromId":"build","toId":"push","type":"Success"}]}}
            """.Replace("@PATH", type == "ws" ? "/web" : "");
        var e = T.New(id, dsl, Cfg());
        async Task<string> Frame()
        {
            if (type == "net") { using var c = await Endpoints.Net.Dial(port); return await Endpoints.Net.Read(c, 4000); }
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new($"ws://127.0.0.1:{port}/web"), default);
            var b = new byte[100];
            return Encoding.UTF8.GetString(b, 0, (await ws.ReceiveAsync(b, new CancellationTokenSource(4000).Token)).Count);
        }
        Assert.Contains("tick", await Frame());
        e.ReloadSelf(dsl);
        Assert.Contains("tick", await Frame());
        T.Del(id);
    }

    /// <summary>Reloading a chain that borrows a pooled server must not restart that server.</summary>
    [Fact]
    public async Task Chain_SharedRestServer_NotRestartedByReload()
    {
        var port = Endpoints.Net.Port();
        var config = Cfg();
        var pool = new NodePool(config);
        config.NodePool = pool;
        var owner = (RestEndpoint)EndpointRegistry.Default.New(RestEndpoint.TypeName, config, new() { ["server"] = $"127.0.0.1:{port}" });
        pool.AddNode(owner);
        await owner.StartAsync();
        string Dsl(string id, string reply) => $$$"""
            {"ruleChain":{"id":"{{{id}}}","root":true},"metadata":{"endpoints":[{"id":"ep","type":"endpoint/http","configuration":{"server":"ref://{{{owner.Id}}}"},
              "routers":[{"id":"r","params":["GET"],"from":{"path":"/{{{id}}}"},"to":{"path":"{{{id}}}","wait":true,"processors":["responseToBody"]}}]}],
              "nodes":[{"id":"a","type":"jsTransform","configuration":{"jsScript":"return {'msg':{'r':'{{{reply}}}'},'metadata':metadata,'msgType':msgType};"}}]}}
            """;
        var (a, b) = (T.New("shared_a", Dsl("shared_a", "a1"), config), T.New("shared_b", Dsl("shared_b", "b1"), config));
        using var http = new HttpClient();
        Task<string> Get(string p) => http.GetStringAsync($"http://127.0.0.1:{port}/{p}");
        Assert.Contains("a1", await Get("shared_a"));
        Assert.Contains("b1", await Get("shared_b"));
        using var cts = new CancellationTokenSource();
        var traffic = Task.Run(async () => { while (!cts.IsCancellationRequested) Assert.Contains("b1", await Get("shared_b")); }, TestContext.Current.CancellationToken);
        for (var i = 0; i < 5; i++) a.ReloadSelf(Dsl("shared_a", "a2"));
        await cts.CancelAsync();
        await traffic; // no request on the other chain was interrupted
        Assert.Contains("a2", await Get("shared_a"));
        T.Del("shared_a");
        Assert.Contains("b1", await Get("shared_b"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{port}/shared_a", TestContext.Current.CancellationToken)).StatusCode);
        T.Del("shared_b");
        owner.Destroy();
    }

    /// <summary>A full request through an HTTP endpoint declared in a chain, with debug logging on.</summary>
    [Fact]
    public async Task Chain_HttpEndpoint_WithDebugLog()
    {
        var port = Endpoints.Net.Port();
        var logs = new ConcurrentQueue<string>();
        var dsl = $$$"""
            {"ruleChain":{"id":"it_http","debugMode":true,"root":true},"metadata":{"endpoints":[{"id":"ep","type":"endpoint/http","configuration":{"server":"127.0.0.1:{{{port}}}"},
              "routers":[{"id":"r","params":["POST"],"from":{"path":"/in/:id"},"to":{"path":"it_http","wait":true,"processors":["responseToBody"]}}]}],
              "nodes":[{"id":"a","type":"jsTransform","debugMode":true,"configuration":{"jsScript":"msg.id=metadata.id;return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}]}}
            """;
        T.New("it_http", dsl, Cfg(c => c.OnDebug = (_, flow, node, _, _, _) => logs.Enqueue($"{flow}:{node}")));
        using var http = new HttpClient();
        using var r = await http.PostAsync($"http://127.0.0.1:{port}/in/42", new StringContent("""{"v":1}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal("""{"id":"42","v":1}""", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await T.Until(() => logs.Count >= 2);
        Assert.Equal(["IN:a", "OUT:a"], logs.Order().Select(s => s.ToUpperInvariant().Replace(":A", ":a")));
        T.Del("it_http");
    }
}
