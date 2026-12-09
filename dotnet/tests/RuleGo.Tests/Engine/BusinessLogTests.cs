using RuleGo.Components.Action;
namespace RuleGo.Tests.Engine;

/// <summary>Ported from business_log_test.go.</summary>
public class BusinessLogTests
{
    private static readonly ConcurrentQueue<RuleMsg> Collected = new();
    static BusinessLogTests()
    {
        FunctionsNode.Functions.Register("blOk", (c, m) => { m.SetData(m.GetData().ToUpperInvariant()); c.TellSuccess(m); });
        FunctionsNode.Functions.Register("blFail", (c, m) => { c.TellFailure(m, new RuleGoException("boom")); });
        FunctionsNode.Functions.Register("blCollect", (c, m) => { Collected.Enqueue(m); c.TellSuccess(m); });
    }

    private readonly RuleEnginePool _pool = new();
    private readonly ConcurrentQueue<RuleMsg> _events = new();
    private Config Cfg() => T.Config(c => { c.Logger = null; c.OnDebug = (_, flow, _, m, _, _) => { if (flow.Equals("Log", StringComparison.OrdinalIgnoreCase)) _events.Enqueue(m); }; });
    private List<RuleMsg> Of(string node, string phase) => [.. _events.Where(m => m.Metadata.GetValue("nodeId") == node && m.Metadata.GetValue("phase") == phase)];
    private static string N(string id, string f, string log = "") => $$"""{"id":"{{id}}","type":"functions","configuration":{"functionName":"{{f}}"}{{(log.Length > 0 ? ",\"logConfig\":" + log : "")}}}""";
    private IRuleEngine New(string id, string chainCfg, string[] nodes, params (string, string)[] edges) =>
        _pool.New(id, T.Chain(id, nodes, T.Success(edges), chainCfg.Length > 0 ? ",\"configuration\":" + chainCfg : ""), Options.WithConfig(Cfg()));
    private static Task<(RuleMsg Msg, Exception? Err, string Relation)> Run(IRuleEngine e, string k = "x", string data = "data") => T.Run(e, T.Msg("TEST", data, T.Md(("k", k))));

    [Fact]
    public async Task EndToEnd()
    {
        Collected.Clear();
        New("blog_handler", "", [N("c1", "blCollect")]);
        var e = New("blog_main", """{"logHandler":"blog_handler","logEvents":["chainEnd"]}""", [N("n1", "blOk", """{"before":"进入:${metadata.k}","after":"完成:${data}"}"""), N("n2", "blFail")], ("n1", "n2"));
        Assert.NotNull((await Run(e, "订单1")).Err);
        await T.Until(() => _events.Count >= 3);
        var i = Assert.Single(Of("n1", "in"));
        Assert.Equal(("进入:订单1", "node", "LOG"), (i.GetData(), i.Metadata.GetValue("scope"), i.Type.ToUpperInvariant()));
        Assert.Equal("完成:DATA", Assert.Single(Of("n1", "out")).GetData());
        var end = _events.Single(m => m.Metadata.GetValue("phase") == "end");
        Assert.Equal(("chain", "DATA", "Failure"), (end.Metadata.GetValue("scope"), end.GetData(), end.Metadata.GetValue("relationType")));
        Assert.Contains("boom", end.Metadata.GetValue("error"));
        await T.Until(() => Collected.Count >= 3);
    }

    [Fact]
    public async Task HandlerChainDoesNotLogItself()
    {
        Collected.Clear();
        New("blog_handler2", "", [N("c1", "blCollect", """{"before":"不应出现","after":"不应出现"}""")]);
        var e = New("blog_main2", """{"logHandler":"blog_handler2"}""", [N("n1", "blOk", """{"before":"b"}""")]);
        Assert.Null((await Run(e)).Err);
        await T.Until(() => !Collected.IsEmpty);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Single(_events);
        Assert.Empty(Of("c1", "in"));
    }

    [Fact]
    public async Task MissingHandlerIsHarmless()
    {
        var e = New("blog_main3", """{"logHandler":"no_such_handler"}""", [N("n1", "blOk", """{"after":"done"}""")]);
        var r = await Run(e);
        Assert.Equal((null, "DATA"), (r.Err, r.Msg.GetData()));
    }

    [Fact]
    public async Task ReloadPicksUpNewTemplate()
    {
        static string Dsl(string before) => T.Chain("blog_main4", [N("n1", "blOk", $$"""{"before":"{{before}}"}""")], []);
        var e = _pool.New("blog_main4", Dsl("旧模板"), Options.WithConfig(Cfg()));
        await Run(e);
        await T.Until(() => Of("n1", "in").Count == 1);
        Assert.Equal("旧模板", Of("n1", "in")[0].GetData());
        e.ReloadSelf(Dsl("新模板:${metadata.k}"));
        await Run(e, "y");
        await T.Until(() => Of("n1", "in").Count == 2);
        Assert.Equal("新模板:y", Of("n1", "in")[1].GetData());
    }

    [Fact]
    public async Task JsonFieldsInTemplate()
    {
        var e = New("blog_json", "", [N("n1", "blOk", """{"before":"订单${msg.order.id}用户${msg.user}规格${msg.items[0].sku}"}""")]);
        await Run(e, data: """{"order":{"id":1001},"user":"bob","items":[{"sku":"XL"}]}""");
        await T.Until(() => Of("n1", "in").Count == 1);
        Assert.Equal("订单1001用户bob规格XL", Of("n1", "in")[0].GetData());
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task ChainEndPerBranch_GatedByEndNode(bool endNode, int expected)
    {
        var e = New("blog_fork", """{"logEvents":["chainEnd"]}""", [N("n1", "blOk"), N("n2", "blCollect"), N("n3", "blCollect"), .. endNode ? ["""{"id":"n4","type":"end"}"""] : Array.Empty<string>()],
            [("n1", "n2"), ("n1", "n3"), .. endNode ? [("n2", "n4")] : Array.Empty<(string, string)>()]);
        Assert.Null((await Run(e)).Err);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(expected, _events.Count);
        Assert.All(_events, m => Assert.Equal(("chain", "end", "DATA"), (m.Metadata.GetValue("scope"), m.Metadata.GetValue("phase"), m.GetData())));
    }

    [Fact]
    public async Task SingleJsFilter()
    {
        var e = New("blog_single", """{"logEvents":["chainEnd"]}""", ["""{"id":"n1","type":"jsFilter","configuration":{"jsScript":"return true;"},"logConfig":{"before":"in:${metadata.k}","after":"out"}}"""]);
        await Run(e, data: "{}");
        await T.Until(() => _events.Count >= 3);
    }
}
