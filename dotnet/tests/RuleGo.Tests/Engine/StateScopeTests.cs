using RuleGo.Endpoints;
namespace RuleGo.Tests.Engine;

/// <summary>Host state as an expression scope (Go: state_scope_test.go).</summary>
public class StateScopeTests
{
    /// <summary>Finds the entity in the metadata, then in the chain's vars.</summary>
    private sealed class Snapshots(params (string Entity, IReadOnlyDictionary<string, object?> Values)[] table) : IStateProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentDictionary<string, IReadOnlyDictionary<string, object?>> Table { get; } = new(table.Select(t => KeyValuePair.Create(t.Entity, t.Values)));

        public IReadOnlyDictionary<string, object?>? Get(Context ctx, StateQuery query)
        {
            Interlocked.Increment(ref _calls);
            var entity = query.Metadata.GetValueOrDefault("entity") ?? query.Vars.GetValueOrDefault("entity");
            return entity is null ? null : Table.GetValueOrDefault(entity);
        }
    }

    private static Dict LimitOf(int limit) => new() { ["limit"] = limit };
    private static Snapshots TwoEntities() => new(("e1", LimitOf(150)), ("e2", LimitOf(50)));

    private static string Chain(string node, string info = "") =>
        "{\"ruleChain\":{\"id\":\"scope\",\"name\":\"scope\"" + info + "},\"metadata\":{\"firstNodeIndex\":0,\"nodes\":[" + node + "]}}";
    private static string Expr(string expr) => Chain($$$"""{"id":"n1","type":"exprFilter","name":"f","configuration":{"expr":"{{{expr}}}"}}""");
    private static string Js(string script) => Chain($$$"""{"id":"n1","type":"jsFilter","name":"f","configuration":{"jsScript":"{{{script}}}"}}""");

    private static RuleEngine New(string dsl, IStateProvider provider) =>
        new("scope", dsl, Options.WithConfig(T.Config(c => c.RegisterStateScope("snap", provider))));

    private static async Task<string> Relation(IRuleEngine e, string? entity)
    {
        var (_, err, relation) = await T.Run(e, T.Msg("TEST", "{\"value\":1}", entity is null ? T.Md() : T.Md(("entity", entity))));
        Assert.Null(err);
        return relation;
    }

    [Fact]
    public async Task Expression_ReadsTheScopeOfItsMessage()
    {
        var e = New(Expr("snap.limit > 100"), TwoEntities());
        Assert.Equal(("True", "False"), (await Relation(e, "e1"), await Relation(e, "e2")));
        await e.StopAsync();
    }

    [Fact]
    public async Task UnregisteredScope_IsAnUnknownVariable()
    {
        var e = new RuleEngine("scope", Expr("snap.limit > 100"));
        var (_, err, relation) = await T.Run(e, T.Msg("TEST", "{}", T.Md(("entity", "e1"))));
        Assert.NotNull(err);
        Assert.Equal("Failure", relation);
        await e.StopAsync();
    }

    [Theory]
    [InlineData("ghost")]
    [InlineData(null)]
    public async Task UnknownEntity_GivesAnEmptyScope(string? entity)
    {
        foreach (var dsl in new[] { Expr("len(snap) == 0"), Expr("snap.limit == nil"), Js("return Object.keys(snap).length == 0;") })
        {
            var e = New(dsl, TwoEntities());
            Assert.Equal(("True", "False"), (await Relation(e, entity), await Relation(e, "e1")));
            await e.StopAsync();
        }
    }

    [Fact]
    public async Task NewSnapshot_IsSeenByTheNextMessage()
    {
        var p = TwoEntities();
        foreach (var dsl in new[] { Expr("snap.limit > 100"), Js("return snap.limit > 100;") })
        {
            p.Table["e1"] = LimitOf(150);
            var e = New(dsl, p);
            Assert.Equal("True", await Relation(e, "e1"));
            var calls = p.Calls;
            p.Table["e1"] = LimitOf(50);
            Assert.Equal("False", await Relation(e, "e1"));
            Assert.True(p.Calls > calls);
            await e.StopAsync();
        }
    }

    [Fact]
    public async Task Provider_SeesTheChainsVars()
    {
        const string node = """{"id":"n1","type":"exprFilter","name":"f","configuration":{"expr":"snap.limit > 100"}}""";
        var e = New(Chain(node, ",\"configuration\":{\"vars\":{\"entity\":\"e1\"}}"), TwoEntities());
        Assert.Equal("True", await Relation(e, null));

        // An instance's own vars are what its scopes are resolved from.
        e.Reload(Options.WithVars(new Dictionary<string, string> { ["entity"] = "e2" }));
        Assert.Equal("False", await Relation(e, null));
        await e.StopAsync();
    }

    [Fact]
    public async Task Scope_WinsOverAMetadataKey()
    {
        var e = New(Chain("""{"id":"n1","type":"metadataTransform","name":"m","configuration":{"mapping":{"limit":"snap.limit"},"isNew":false}}"""), TwoEntities());
        var (msg, err, _) = await T.Run(e, T.Msg("TEST", "{}", T.Md(("entity", "e1"), ("snap", "stray"))));
        Assert.Null(err);
        Assert.Equal(("150", "stray"), (msg.Metadata.GetValue("limit"), msg.Metadata.GetValue("snap")));
        await e.StopAsync();
    }

    [Fact]
    public async Task Script_NeverSeesTheLastMessagesScope()
    {
        var e = New(Js("return snap.limit > 100;"), TwoEntities());
        foreach (var (entity, relation) in new[] { ("e1", "True"), ("e2", "False"), ("e1", "True"), ("e2", "False") })
            Assert.Equal(relation, await Relation(e, entity));
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(async i => (Even: i % 2 == 0, Relation: await Relation(e, i % 2 == 0 ? "e1" : "e2"))));
        Assert.All(results, r => Assert.Equal(r.Even ? "True" : "False", r.Relation));
        await e.StopAsync();
    }

    /// <summary>Any field evaluated per message can use a scope, here the chain to call.</summary>
    [Fact]
    public async Task FlowNode_TakesItsTargetFromTheScope()
    {
        string Sub(string id) => T.Chain(id, [T.Js(id)], []);
        var pool = new RuleEnginePool();
        foreach (var id in new[] { "day", "night" }) pool.New(id, Sub(id));
        var provider = new Snapshots(("e1", new Dict { ["subChain"] = "day" }), ("e2", new Dict { ["subChain"] = "night" }));
        var e = pool.New("scope", Chain("""{"id":"n1","type":"flow","name":"f","configuration":{"targetId":"${snap.subChain}","extend":true}}"""),
            Options.WithConfig(T.Config(c => c.RegisterStateScope("snap", provider))));
        foreach (var (entity, target) in new[] { ("e1", "day"), ("e2", "night") })
            Assert.Equal(target, (await T.Run(e, T.Msg("TEST", "{}", T.Md(("entity", entity))))).Msg.GetData());
        pool.Stop();
    }

    /// <summary>A snapshot is shared by all messages, so a script gets its own copy.</summary>
    [Fact]
    public async Task Script_CannotChangeTheSnapshot()
    {
        var p = TwoEntities();
        var e = New(Js("snap.limit = snap.limit - 100; return snap.limit > 0;"), p);
        Assert.Equal(("True", "True"), (await Relation(e, "e1"), await Relation(e, "e1")));
        Assert.Equal(150, p.Table["e1"]["limit"]);
        await e.StopAsync();
    }

    /// <summary>A host map that is not an IDictionary reads like any other.</summary>
    [Fact]
    public async Task HostsOwnMapType_Works()
    {
        var e = New(Expr("snap.limit > 100 && len(snap) == 1 && snap.none == nil"), new Snapshots(("e1", new ReadOnlyMap(LimitOf(150)))));
        Assert.Equal("True", await Relation(e, "e1"));
        await e.StopAsync();
    }

    private sealed class ReadOnlyMap(Dict items) : IReadOnlyDictionary<string, object?>
    {
        public object? this[string key] => items[key];
        public IEnumerable<string> Keys => items.Keys;
        public IEnumerable<object?> Values => items.Values;
        public int Count => items.Count;
        public bool ContainsKey(string key) => items.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => items.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Broken : IStateProvider
    {
        public IReadOnlyDictionary<string, object?> Get(Context ctx, StateQuery query) => throw new InvalidOperationException("no snapshot yet");
    }

    [Fact]
    public async Task ThrowingProvider_FailsTheNode()
    {
        foreach (var dsl in new[] { Expr("snap.limit > 100"), Js("return snap.limit > 100;") })
        {
            var e = New(dsl, new Broken());
            var (_, err, relation) = await T.Run(e, T.Msg("TEST", "{}"));
            Assert.Equal("Failure", relation);
            Assert.Contains("no snapshot yet", err!.Message);
            await e.StopAsync();
        }
    }

    /// <summary>A component run without a chain, as an endpoint's "component:" route does, resolves scopes from its message too.</summary>
    [Fact]
    public async Task StandaloneComponent_ReadsTheScope()
    {
        var config = T.Config(c => c.RegisterStateScope("snap", TwoEntities()));
        var node = config.ComponentsRegistry!.NewNode("jsFilter");
        node.Init(config, new() { ["jsScript"] = "return snap.limit > 100;" });
        foreach (var (entity, expected) in new[] { ("e1", "True"), ("e2", "False") })
        {
            var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctx = new DefaultRuleContext(Context.Background, config, null, null, null, null, (_, _, _, relation) => ended.TrySetResult(relation), null);
            var msg = T.Msg("TEST", "{}", T.Md(("entity", entity)));
            ctx.AsTerminal(msg);
            await node.OnMsgAsync(ctx, msg);
            Assert.Equal(expected, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("1abc")]
    [InlineData("my-snap")]
    [InlineData("my snap")]
    [InlineData("snap\n")]
    [InlineData("class")]
    [InlineData("undefined")]
    [InlineData("vars")]
    [InlineData("global")]
    [InlineData("msg")]
    [InlineData("metadata")]
    [InlineData("id")]
    [InlineData("ts")]
    [InlineData("data")]
    [InlineData("msgType")]
    [InlineData("dataType")]
    public void UnusableNames_AreRejected(string name)
    {
        Assert.ThrowsAny<RuleGoException>(() => StateScopeName.Validate(name));
        Assert.ThrowsAny<RuleGoException>(() => new Config().RegisterStateScope(name, TwoEntities()));
    }

    [Fact]
    public void UsableNames_AreAccepted()
    {
        StateScopeName.Validate("snap");
        StateScopeName.Validate("_s2");
        Assert.Throws<ArgumentNullException>(() => new Config().RegisterStateScope("snap", null!));
    }

    /// <summary>Scopes put in the dictionary directly are checked when an engine loads, and when it reloads with a new configuration.</summary>
    [Fact]
    public async Task BadScopes_FailTheLoadAndTheReload()
    {
        var running = New(Expr("snap.limit > 100"), TwoEntities());
        foreach (var (name, provider) in new (string, IStateProvider?)[] { ("msg", TwoEntities()), ("a.b", TwoEntities()), ("snap", null) })
        {
            var config = T.Config(c => c.StateScopes = new() { [name] = provider! });
            Assert.ThrowsAny<RuleGoException>(() => new RuleEngine("scope", Expr("snap.limit > 100"), Options.WithConfig(config)));
            Assert.ThrowsAny<RuleGoException>(() => running.Reload(Options.WithConfig(config)));
            Assert.Equal("True", await Relation(running, "e1"));
        }
        await running.StopAsync();
    }
}
