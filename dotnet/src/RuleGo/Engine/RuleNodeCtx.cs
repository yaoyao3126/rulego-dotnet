namespace RuleGo.Engine;

/// <summary>A configured node instance inside a chain. Reload swaps the node atomically.</summary>
public class RuleNodeCtx : ISharedNodeCtx
{
    private sealed record State(INode? Node, RuleNode Definition, Config Config);
    private State _state;
    private readonly bool _netResource;

    public RuleChainCtx? ChainCtx { get; }

    private RuleNodeCtx(RuleChainCtx? chain, State state, bool netResource) => (ChainCtx, _state, _netResource) = (chain, state, netResource);

    public static RuleNodeCtx Init(Config config, RuleChainCtx? chainCtx, AspectList? aspects, RuleNode def, bool netResource = false) =>
        new(chainCtx, Build(config, chainCtx, aspects ?? AspectList.Empty, def, netResource), netResource);

    internal static RuleNodeCtx Placeholder(Config config, RuleChainCtx chainCtx) => new(chainCtx, new(null, new RuleNode(), config), false);

    private static State Build(Config config, RuleChainCtx? chainCtx, AspectList aspects, RuleNode def, bool netResource)
    {
        foreach (var a in aspects.Of<IOnNodeBeforeInitAspect>()) Step(def, "OnNodeBeforeInit", () => a.OnNodeBeforeInit(config, def));
        INode node;
        try { node = config.ComponentsRegistry!.NewNode(def.Type); }
        catch (RuleGoException e) { throw Failure(def, "new", e); }
        def.Configuration ??= [];
        var configuration = NodeConfiguration(config, chainCtx, def, netResource);
        Step(def, "init", () => node.Init(config, configuration));
        if (chainCtx is not null) RecordDependencies(chainCtx, def);
        return new(node, def, config);
    }

    /// <summary>Runs one build step; whatever it throws is reported against the node.</summary>
    private static void Step(RuleNode def, string what, Action step)
    {
        try { step(); }
        catch (Exception e) { throw Failure(def, what, e); }
    }

    private static RuleGoException Failure(RuleNode def, string what, Exception e) => new($"nodeType:{def.Type} for id:{def.Id} {what} error:{e.Message}", e);

    /// <summary>The node's configuration with variables substituted, plus its chain, its own definition and the net-resource flag.</summary>
    private static Configuration NodeConfiguration(Config config, RuleChainCtx? chainCtx, RuleNode def, bool netResource)
    {
        var configuration = ProcessVariables(config, chainCtx, def.Configuration!);
        if (netResource) configuration[Keys.IsInitNetResource] = true;
        configuration[Keys.ChainCtx] = chainCtx;
        configuration[Keys.SelfDefinition] = def;
        return configuration;
    }

    /// <summary>Nodes of the same chain that this node's configuration refers to by id.</summary>
    private static void RecordDependencies(RuleChainCtx chainCtx, RuleNode def)
    {
        foreach (var id in DslUtil.ExtractReferencedNodeIds(def.Configuration!))
            if (DslUtil.IsNodeIdDefined(chainCtx.Definition, id)) chainCtx.AddNodeDependency(def.Id, id);
    }

    private static Configuration ProcessVariables(Config config, RuleChainCtx? chainCtx, Configuration configuration)
    {
        var vars = chainCtx is null ? null : new Dictionary<string, string>(chainCtx.Vars);
        var env = new Dict
        {
            [Keys.Global] = config.Properties.Values(),
            [Keys.Vars] = vars ?? [],
            [Keys.RuleChain] = chainCtx?.Definition.Info,
        };
        var result = new Configuration();
        foreach (var (k, v) in configuration) result[k] = Process(env, v);
        if (chainCtx is not null)
        {
            result[Keys.Vars] = vars;
            result[Keys.Secrets] = new Dictionary<string, string>(chainCtx.Secrets);
        }
        return result;
    }

    private static object? Process(Dict env, object? value) => value switch
    {
        string s => Template.Replace(s, env),
        Dict m => m.ToDictionary(p => p.Key, p => Process(env, p.Value)),
        List<object?> l => l.ConvertAll(x => Process(env, x)),
        _ => value,
    };

    private State Current => Volatile.Read(ref _state);

    public string Type => Current.Node?.Type ?? "";
    public INode New() => Current.Node?.New() ?? throw new RuleGoException("node is nil");
    public void Init(Config ruleConfig, Configuration configuration) => Current.Node?.Init(ruleConfig, configuration);
    public Config Config => Current.Config;
    public bool IsDebugMode => Current.Definition.DebugMode;
    public RuleNode SelfDefinition => Current.Definition;
    public INode? Node => Current.Node;
    public RuleNodeId GetNodeId() => new(Current.Definition.Id);
    public string Dsl() => Current.Config.Parser!.EncodeRuleNode(Current.Definition);
    public INodeCtx? GetNodeById(RuleNodeId nodeId) => null;
    public object? GetNode() => Current.Node;

    public object? GetInstance() => Shared.GetInstance();
    public ValueTask<object?> GetInstanceAsync() => Shared.GetInstanceAsync();

    private ISharedNode Shared => Current.Node switch
    {
        null => throw new RuleGoException("node is nil"),
        ISharedNode s => s,
        _ => throw new RuleGoException($"node {Current.Definition.Id} does not implement SharedNode"),
    };

    public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => Current.Node?.OnMsgAsync(ctx, msg) ?? ValueTask.CompletedTask;

    public void ReloadSelf(string def) => ReloadSelf(Current.Config.Parser!.DecodeRuleNode(def));

    /// <summary>Builds the replacement first, so a bad definition leaves the running node in place.</summary>
    public void ReloadSelf(RuleNode def)
    {
        var old = Interlocked.Exchange(ref _state, Build(Current.Config, ChainCtx, ChainCtx?.Aspects ?? AspectList.Empty, def, _netResource));
        old.Node?.Destroy();
    }

    public void Destroy() => Current.Node?.Destroy();
}
