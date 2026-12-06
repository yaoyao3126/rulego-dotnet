using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using RuleGo.Components.Action;
using RuleGo.Components.External;
using RuleGo.Components.Filter;
using RuleGo.Tests.Golden;
namespace RuleGo.Tests.Engine;

/// <summary>Component tests that need a live dependency, cancellation or concurrency, so they cannot be replayed from a recording.</summary>
public class ComponentTests
{
    private static Config Cfg(Action<Config>? f = null) => T.Config(c => { c.Logger = null; c.Cache = new MemoryCache(TimeSpan.FromMinutes(1)); f?.Invoke(c); });

    private static async Task<List<(RuleMsg Msg, Exception? Err, string Relation)>> Run(INode node, Configuration conf, RuleMsg msg, Config? config = null, int expect = 1, Context? ctx = null)
    {
        config ??= Cfg();
        node.Init(config, conf);
        var got = new List<(RuleMsg, Exception?, string)>();
        var rc = new MockRuleContext(config, (m, r, e) => { var copy = m.Copy(); lock (got) got.Add((copy, e, r)); });
        if (ctx is not null) rc.Context = ctx;
        await node.OnMsgAsync(rc, msg);
        await T.Until(() => { lock (got) return got.Count >= expect; });
        return got;
    }

    private static async Task<(WebApplication App, string Url)> Http(RequestDelegate handler)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        app.Run(handler);
        await app.StartAsync();
        return (app, app.Urls.First());
    }

    [Fact]
    public async Task RestApiCall_MethodsHeadersBodyStatusProxy()
    {
        var (app, url) = await Http(async c =>
        {
            if (c.Request.Path == "/fail") { c.Response.StatusCode = 503; await c.Response.WriteAsync("busy"); return; }
            var body = await new StreamReader(c.Request.Body).ReadToEndAsync();
            c.Response.Headers["X-Out"] = "o";
            await c.Response.WriteAsync($"{c.Request.Method} {c.Request.Path}{c.Request.QueryString} {c.Request.Headers["X-In"]} {body}");
        });
        await using var _ = app;
        var msg = () => T.Msg("M", """{"t":60}""", T.Md(("id", "7")));
        var r = (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url + "/a/${metadata.id}?t=${msg.t}", ["requestMethod"] = "POST", ["headers"] = new Dict { ["X-In"] = "${metadata.id}" } }, msg()))[0];
        Assert.Equal(("Success", "POST /a/7?t=60 7 {\"t\":60}", "200"), (r.Relation, r.Msg.GetData(), r.Msg.Metadata.GetValue("statusCode")));
        r = (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url + "/", ["requestMethod"] = "GET", ["withoutRequestBody"] = true }, msg()))[0];
        Assert.Equal("GET /  ", r.Msg.GetData());
        r = (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url + "/", ["requestMethod"] = "PUT", ["body"] = """{"x":"${msg.t}"}""" }, msg()))[0];
        Assert.Equal("PUT /  {\"x\":\"60\"}", r.Msg.GetData());
        r = (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url + "/fail" }, msg()))[0];
        Assert.Equal(("Failure", "503"), (r.Relation, r.Msg.Metadata.GetValue("statusCode")));
        Assert.Equal("Failure", (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url, ["enableProxy"] = true, ["proxyScheme"] = "http", ["proxyHost"] = "127.0.0.1", ["proxyPort"] = 1 }, msg()))[0].Relation);
        Assert.Equal("Failure", (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = "http://127.0.0.1:1/" }, msg()))[0].Relation);
    }

    [Fact]
    public async Task RestApiCall_ServerSentEvents()
    {
        var (app, url) = await Http(async c =>
        {
            c.Response.ContentType = "text/event-stream";
            foreach (var d in (string[])["one", "two", "[DONE]"]) { await c.Response.WriteAsync($"data: {d}\n\n"); await c.Response.Body.FlushAsync(); }
        });
        await using var _ = app;
        var all = await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url, ["headers"] = new Dict { ["Accept"] = "text/event-stream" } }, T.Msg("chat", "{}"), expect: 3);
        Assert.Equal(["one", "two", "[DONE]"], all.Take(3).Select(x => x.Msg.GetData()));
        Assert.Equal("data", all[0].Msg.Metadata.GetValue("eventType"));
    }

    [Fact]
    public async Task RestApiCall_Timeout()
    {
        var (app, url) = await Http(c => Task.Delay(3000, c.RequestAborted));
        await using var _ = app;
        Assert.Equal("Failure", (await Run(new RestApiCallNode(), new() { ["restEndpointUrlPattern"] = url, ["readTimeoutMs"] = 200 }, T.Msg("M", "{}")))[0].Relation);
    }

    [Fact]
    public async Task Exec_OutputAndCancel()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "uses ls and sleep");
        var deny = Cfg(c => c.Properties["execNodeMode"] = "deny");
        var ls = (await Run(new ExecCommandNode(), new() { ["cmd"] = "ls", ["args"] = new List<object?> { "${dir}", "-l" }, ["replaceData"] = true }, T.Msg("M", "{}", T.Md(("dir", "/")), DataTypes.Text), deny))[0];
        Assert.Equal("Success", ls.Relation);
        Assert.Contains("etc", ls.Msg.GetData());
        Assert.Equal("Failure", (await Run(new ExecCommandNode(), new() { ["cmd"] = "ls", ["args"] = new List<object?> { "/no/such/dir" } }, T.Msg("M", "{}"), deny))[0].Relation);
        using var h = Context.Background.WithTimeout(TimeSpan.FromMilliseconds(200));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("Failure", (await Run(new ExecCommandNode(), new() { ["cmd"] = "sleep", ["args"] = new List<object?> { "30" } }, T.Msg("M", "{}"), deny, ctx: h.Context))[0].Relation);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Cache_SetGetDelete()
    {
        var c = Cfg();
        static Dict K(string key, string level = "chain") => new() { ["key"] = key, ["level"] = level };
        await Run(new CacheSetNode(), new() { ["items"] = new List<object?> { new Dict { ["key"] = "k1", ["level"] = "chain", ["value"] = "${msg.v}", ["ttl"] = "1h" }, new Dict { ["key"] = "g1", ["level"] = "global", ["value"] = "G", ["ttl"] = "1h" } } }, T.Msg("M", """{"v":"V"}"""), c);
        var get = (await Run(new CacheGetNode(), new() { ["keys"] = new List<object?> { K("k1"), K("g1", "global") }, ["outputMode"] = 1 }, T.Msg("M", "{}"), c))[0];
        Assert.Equal("Success", get.Relation);
        Assert.Contains("\"V\"", get.Msg.GetData());
        get = (await Run(new CacheGetNode(), new() { ["keys"] = new List<object?> { K("k1") }, ["outputMode"] = 0 }, T.Msg("M", "{}"), c))[0];
        Assert.Equal("V", get.Msg.Metadata.GetValue("k1"));
        Assert.Equal("Failure", (await Run(new CacheGetNode(), new() { ["keys"] = new List<object?> { K("none") }, ["whenKeyNotFound"] = "failure" }, T.Msg("M", "{}"), c))[0].Relation);
        await Run(new CacheDeleteNode(), new() { ["keys"] = new List<object?> { K("k1") } }, T.Msg("M", "{}"), c);
        Assert.Equal("Failure", (await Run(new CacheGetNode(), new() { ["keys"] = new List<object?> { K("k1") }, ["whenKeyNotFound"] = "failure" }, T.Msg("M", "{}"), c))[0].Relation);
    }

    private sealed class Slow(string relation, int ms) : NodeBase
    {
        public override string Type => "slow";
        public override INode New() => new Slow(relation, ms);
        public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) { await Task.Delay(ms); await ctx.TellNext(msg, relation); }
    }

    /// <summary>TestGroupFilterConcurrencySafety, RaceCondition and Timeout.</summary>
    [Fact]
    public async Task GroupFilter_ConcurrencyAndTimeout()
    {
        async Task<string> One(bool all, int min, double timeout, params (string Rel, int Ms)[] nodes)
        {
            var children = nodes.Index().ToDictionary(x => "n" + x.Index, x => (INode)new Slow(x.Item.Rel, x.Item.Ms));
            var node = new GroupFilterNode();
            var config = Cfg();
            node.Init(config, new() { ["allMatches"] = all, ["nodeIds"] = string.Join(',', children.Keys), ["timeout"] = timeout });
            var results = new ConcurrentQueue<string>();
            await node.OnMsgAsync(new MockRuleContext(config, (_, r, _) => results.Enqueue(r), children), T.Msg("M", "{}"));
            await T.Until(() => !results.IsEmpty);
            await Task.Delay(min);
            return string.Join(',', results); // exactly one outcome
        }
        var runs = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => One(true, 5, 10, ("True", i % 3), ("True", 1), ("True", i % 5))));
        Assert.All(runs, r => Assert.Equal("True", r));
        runs = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => One(true, 10, 10, ("True", i % 3), ("False", 1), ("False", i % 5))));
        Assert.All(runs, r => Assert.Equal("False", r));
        runs = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => One(false, 10, 10, ("False", i % 3), ("True", 1), ("True", i % 5))));
        Assert.All(runs, r => Assert.Equal("True", r));
        Assert.Equal("Failure", await One(true, 5, 1, ("True", 4000)));
    }

    /// <summary>TestFetchNodeOutputNode: reads another node's output by id.</summary>
    [Fact]
    public async Task FetchNodeOutput()
    {
        var e = T.New(T.Id(), T.Chain("f", [T.Js("a", "msg={'from':'a'};metadata.m='1';return {'msg':msg,'metadata':metadata,'msgType':'A'};"), T.Js("b", "msg={'from':'b'};return {'msg':msg,'metadata':metadata,'msgType':'B'};"), """{"id":"f","type":"fetchNodeOutput","configuration":{"nodeId":"a"}}"""], T.Success(("a", "b"), ("b", "f"))), Cfg());
        var r = await T.Run(e, T.Msg("M", "{}"));
        Assert.Equal(("Success", """{"from":"a"}"""), (r.Relation, r.Msg.GetData()));
        T.Del(e.Id);
        e = T.New(T.Id(), T.Chain("f", ["""{"id":"f","type":"fetchNodeOutput","configuration":{"nodeId":"missing"}}"""], []), Cfg());
        var miss = await T.Run(e, T.Msg("M", "current data", dataType: DataTypes.Text));
        Assert.Equal(("Failure", "current data"), (miss.Relation, miss.Msg.GetData())); // the current message is kept
        Assert.NotNull(miss.Err);
        T.Del(e.Id);
        // Go TestFetchNodeOutputNodeType/New/Destroy.
        var node = new Components.Action.FetchNodeOutputNode();
        Assert.Equal("fetchNodeOutput", node.Type);
        Assert.Equal("", ((Components.Action.FetchNodeOutputNode)node.New()).Config.NodeId);
        node.Destroy();
    }

    /// <summary>Go TestJsFilterNodeDataTypeDebug and TestExprTransformNodeDestroy.</summary>
    [Fact]
    public async Task JsFilter_DataTypeIsString_ExprTransformDestroy()
    {
        var js = new Components.Filter.JsFilterNode();
        js.Init(Cfg(), new() { ["jsScript"] = "return String(dataType) === 'JSON';" });
        string? rel = null;
        Exception? err = null;
        await js.OnMsgAsync(new MockRuleContext(Cfg(), (_, r, e) => (rel, err) = (r, e)), T.Msg("TEST", "test data"));
        Assert.Equal(("True", null), (rel, err));
        js.Destroy();
        var expr = new Components.Transform.ExprTransformNode();
        expr.Init(Cfg(), new() { ["expr"] = "msg.temperature * 2" });
        expr.Destroy();
    }
}
