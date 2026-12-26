namespace RuleGo.Tests.Engine;

/// <summary>One definition run as several instances with their own vars (Go: instance_vars_test.go).</summary>
public class InstanceVarsTests
{
    private const string LimitNode = """{"id":"n1","type":"exprFilter","name":"f","configuration":{"expr":"msg.value > ${vars.limit}"}}""";
    private const string ChainIdNode = """{"id":"n1","type":"jsTransform","name":"t","configuration":{"jsScript":"metadata['chainId']='${ruleChain.id}'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}""";

    private static string Chain(string node, string configuration = "", string endpoints = "") =>
        "{\"ruleChain\":{\"id\":\"tpl\",\"name\":\"tplChain\"" + configuration + "},\"metadata\":{\"firstNodeIndex\":0," + endpoints + "\"nodes\":[" + node + "]}}";

    /// <summary>Compares msg.value with vars.limit, 5 by default.</summary>
    private static readonly string WithDefault = Chain(LimitNode, ",\"configuration\":{\"vars\":{\"limit\":\"5\"}}");
    private static readonly string NoDefault = Chain(LimitNode);
    private static readonly string ShowsChainId = Chain(ChainIdNode);

    private static Dictionary<string, string> Limit(string value) => new() { ["limit"] = value };
    private static RuleMsg Value(int value) => T.Msg("TEST", $"{{\"value\":{value}}}");

    private static async Task<string> Relation(IRuleEngine e, int value)
    {
        var (_, err, relation) = await T.Run(e, Value(value));
        Assert.Null(err);
        return relation;
    }

    private static async Task<string> ChainIdSeenByScript(IRuleEngine e) => (await T.Run(e, Value(1))).Msg.Metadata.GetValue("chainId");

    [Fact]
    public async Task Vars_OverrideTheChainsDefaults()
    {
        var e = new RuleEngine("inst1", WithDefault, Options.WithVars(Limit("10")));
        Assert.Equal(Limit("10"), e.Vars);
        Assert.Equal("10", Str.ToStringMap(e.Definition.Info.Configuration![Keys.Vars])["limit"]);
        Assert.Equal(("True", "False"), (await Relation(e, 15), await Relation(e, 7)));
        await e.StopAsync();
    }

    [Fact]
    public async Task Vars_AreCopiedInAndOut()
    {
        var given = Limit("10");
        var e = new RuleEngine("inst1", WithDefault, Options.WithVars(given));
        given["limit"] = "1";
        e.Vars!["limit"] = "2";
        e.Reload();
        Assert.Equal(Limit("10"), e.Vars);
        Assert.Equal("False", await Relation(e, 7));
        Assert.Null(new RuleEngine("plain", WithDefault).Vars);
        await e.StopAsync();
    }

    [Fact]
    public async Task Reload_KeepsVars_UnlessGivenNewOnes()
    {
        var e = new RuleEngine("inst1", WithDefault, Options.WithVars(Limit("10")));
        e.ReloadSelf(WithDefault);
        Assert.Equal(Limit("10"), e.Vars);
        Assert.Equal(("True", "False"), (await Relation(e, 15), await Relation(e, 7)));

        e.ReloadSelf(WithDefault, Options.WithVars(Limit("3")));
        Assert.Equal(Limit("3"), e.Vars);
        Assert.Equal(("True", "True"), (await Relation(e, 5), await Relation(e, 15)));
        await e.StopAsync();
    }

    [Fact]
    public async Task MissingVars_FailTheLoad_OnlyForInstances()
    {
        var node = Assert.ThrowsAny<RuleGoException>(() => new RuleEngine("inst1", NoDefault, Options.WithVars(new Dictionary<string, string> { ["other"] = "1" })));
        Assert.Equal("missing vars: limit", node.Message);

        var endpoints = """
            "endpoints":[{"id":"e1","type":"endpoint/schedule","routers":[{"id":"r1","from":{"id":"s1","path":"${vars.cron}"},"to":{"id":"n1"}}]}],
            """;
        var endpoint = Assert.ThrowsAny<RuleGoException>(() => new RuleEngine("inst2", Chain(LimitNode.Replace("${vars.limit}", "1"), endpoints: endpoints), Options.WithVars(null)));
        Assert.Equal("missing vars: cron", endpoint.Message);

        var given = new RuleEngine("inst1b", NoDefault, Options.WithVars(Limit("8")));
        Assert.Equal("True", await Relation(given, 9));
        await given.StopAsync();
        await new RuleEngine("legacy", WithDefault).StopAsync();
    }

    /// <summary>A failed reload leaves the old definition running, so Vars must still describe that one: on missing vars, and when the new chain does not build.</summary>
    [Fact]
    public async Task FailedReload_KeepsTheRunningVars()
    {
        var e = new RuleEngine("inst1", NoDefault, Options.WithVars(Limit("10")));
        Assert.ThrowsAny<RuleGoException>(() => e.ReloadSelf(NoDefault, Options.WithVars(new Dictionary<string, string> { ["other"] = "1" })));
        Assert.Equal(Limit("10"), e.Vars);

        Assert.ThrowsAny<RuleGoException>(() => e.ReloadSelf(Chain("""{"id":"n1","type":"no-such-node","configuration":{}}"""), Options.WithVars(Limit("1"))));
        Assert.Equal(Limit("10"), e.Vars);
        e.Reload();
        Assert.Equal(("True", "False"), (await Relation(e, 15), await Relation(e, 7)));
        await e.StopAsync();
    }

    [Fact]
    public async Task InstanceId_ReplacesTheDefinitionId()
    {
        var e = new RuleEngine("tpl@1", ShowsChainId, Options.WithVars(null));
        Assert.Equal("tpl@1", e.Definition.Info.Id);
        Assert.Empty(e.Aliases);
        Assert.Equal("tpl@1", await ChainIdSeenByScript(e));

        e.Reload();
        Assert.Equal(("tpl@1", "tpl@1"), (e.Definition.Info.Id, e.RootRuleChainCtx!.GetNodeId().Id));
        Assert.Equal([], e.Vars!);

        e.ReloadSelf(WithDefault, Options.WithVars(Limit("7")));
        Assert.Equal("tpl@1", e.Definition.Info.Id);
        Assert.Equal(Limit("7"), e.Vars);
        Assert.Equal(("False", "True"), (await Relation(e, 5), await Relation(e, 10)));
        await e.StopAsync();
    }

    [Fact]
    public async Task PlainEngine_KeepsTheDefinitionId()
    {
        var e = new RuleEngine("registered-id", ShowsChainId);
        Assert.Equal(("tpl", "registered-id"), (e.Definition.Info.Id, e.RootRuleChainCtx!.GetNodeId().Id));
        Assert.Contains("tpl", e.Aliases);
        Assert.Equal("tpl", await ChainIdSeenByScript(e));
        e.Reload();
        Assert.Equal("tpl", e.Definition.Info.Id);
        await e.StopAsync();
    }

    [Fact]
    public void Pool_FindsInstancesByEngineIdOnly()
    {
        var pool = new RuleEnginePool();
        var (one, two) = (pool.New("tpl@1", ShowsChainId, Options.WithVars(null)), pool.New("tpl@2", ShowsChainId, Options.WithVars(null)));
        Assert.Null(pool.Get("tpl"));
        Assert.Same(one, pool.Get("tpl@1"));
        Assert.Same(two, pool.Get("tpl@2"));
        pool.Del("tpl@1");
        Assert.Null(pool.Get("tpl@1"));
        Assert.Same(two, pool.Get("tpl@2"));
        pool.Stop();
    }

    [Fact]
    public void EndpointRoutes_ToTheChainItself_FollowTheInstanceId()
    {
        RouterDsl To(string path) => new() { From = new() { Path = "*/5 * * * * *" }, To = new() { Path = path } };
        var def = new RuleChain { Info = { Id = "tpl" }, Metadata = { Endpoints = [new() { Id = "e1", Routers = [To("chain:tpl:n1"), To("chain:tpl"), To("chain:other:n1"), To("chain:tpl@other:n1")] }] } };
        DslUtil.BindInstanceDef(def, "tpl@k1", Limit("5"));
        Assert.Equal("tpl@k1", def.Info.Id);
        Assert.Equal(["chain:tpl@k1:n1", "chain:tpl@k1", "chain:other:n1", "chain:tpl@other:n1"], def.Metadata.Endpoints[0].Routers!.Select(r => r.To.Path));
    }

    /// <summary>The point of the rewrite: two instances of one definition each get the ticks of their own timer.</summary>
    [Fact]
    public async Task Timers_ReachTheirOwnInstance()
    {
        var endpoints = """
            "endpoints":[{"id":"tick","type":"endpoint/schedule","name":"tick","configuration":{},"routers":[{"from":{"path":"* * * * * *"},"to":{"path":"chain:tpl:n1"}}]}],
            """;
        var ends = new ConcurrentQueue<string>();
        var config = T.Config(c => c.OnEnd = (_, m, _, _) => ends.Enqueue(m.Metadata.GetValue("chainId") + m.Metadata.GetValue("who")));
        var node = ChainIdNode.Replace("return {", "metadata['who']='${vars.who}'; return {");
        var pool = new RuleEnginePool();
        foreach (var who in new[] { "a", "b" })
            pool.New("tpl@" + who, Chain(node, ",\"root\":true", endpoints), Options.WithConfig(config), Options.WithVars(new Dictionary<string, string> { ["who"] = who }));
        await T.Until(() => ends.Contains("tpl@aa") && ends.Contains("tpl@bb"), what: "a tick in each instance");
        pool.Stop();
        Assert.Equal(["tpl@aa", "tpl@bb"], ends.Distinct().Order());
    }

    [Fact]
    public void CheckMissingVars_ListsNamesOnce_Sorted()
    {
        var def = new RuleChain
        {
            Info = { Configuration = new() { [Keys.Vars] = new Dict { ["limit"] = "5" } } },
            Metadata =
            {
                Endpoints = [new() { Processors = ["${vars.epProcessor}"], Routers = [new() { From = new() { Path = "topic/${vars.topic}" }, To = new() { Path = "${vars.missingTo}" } }] }],
                Nodes =
                [
                    new() { Id = "n1", Configuration = new() { ["expr"] = "msg.x > ${vars.limit}" } },
                    new()
                    {
                        Id = "n2", Configuration = new()
                        {
                            ["nested"] = new Dict { ["cmd"] = "run ${ vars.absent }" },
                            ["list"] = new List<object?> { "${vars.limit}", "${vars.alsoMissing}", "${vars.my-topic}", "${msg.drop}" },
                        },
                    },
                ],
            },
        };
        Assert.Equal(["absent", "alsoMissing", "epProcessor", "missingTo", "my-topic", "topic"], DslUtil.CheckMissingVars(def, Limit("5")));
        string[] all = ["limit", "absent", "alsoMissing", "epProcessor", "missingTo", "my-topic", "topic"];
        Assert.Empty(DslUtil.CheckMissingVars(def, all.ToDictionary(n => n, _ => "x")));
    }
}
