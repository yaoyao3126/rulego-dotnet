namespace RuleGo.Engine;

internal sealed record NodeAspects(IAroundAspect[] Around, IBeforeAspect[] Before, IAfterAspect[] After)
{
    public static NodeAspects Split(AspectList l) => new(l.Of<IAroundAspect>(), l.Of<IBeforeAspect>(), l.Of<IAfterAspect>());
}

internal sealed class ResourceRegistry : IResourceRegistry
{
    private readonly ConcurrentDictionary<string, object> _items = new();
    public bool TryLookup(string id, out object? resource) => _items.TryGetValue(id, out resource!);
    public void Register(string id, object resource) => _items[id] = resource;
    public void Unregister(string id) => _items.TryRemove(id, out _);
    public void CopyTo(ResourceRegistry other) { foreach (var (k, v) in _items) other._items[k] = v; }
}

/// <summary>A live rule chain: nodes, routes and caches. Reload builds a complete new graph and swaps it in.</summary>
public sealed class RuleChainCtx : IChainCtx, IChainStatuses, IParentProvider
{
    private sealed class Graph
    {
        public required RuleChain Definition;
        public required Config Config;
        public required AspectList Aspects;
        public required NodeAspects NodeAspects;
        public readonly List<RuleNodeId> NodeIds = [];
        public readonly Dictionary<RuleNodeId, INodeCtx> Nodes = [];
        public readonly Dictionary<RuleNodeId, List<RuleNodeRelation>> Routes = [];
        public readonly Dictionary<RuleNodeId, List<RuleNodeId>> Parents = [];
        public readonly ConcurrentDictionary<(RuleNodeId, string), INodeCtx[]> RelationCache = new();
        public readonly ConcurrentDictionary<string, Dictionary<string, List<string>>> JoinAncestors = new();
        public readonly Dictionary<string, List<string>> Dependencies = [];
        public readonly List<string> Referenced = [];
        public Dictionary<string, string> Vars = [];
        public Dictionary<string, string> Secrets = [];
        public bool IsEmpty, HasEndNode;
        public LcaCalculator? Lca;
        public DefaultRuleContext? Root;
    }

    private readonly Lock _lock = new();
    private readonly ResourceRegistry _resources = new();
    private Graph _g = null!;
    private IRuleEnginePool? _pool;

    public RuleNodeId Id { get; internal set; } = new("", ComponentType.Chain);

    private RuleChainCtx() { }

    public static RuleChainCtx Init(Config config, AspectList? aspects, RuleChain def, IRuleEnginePool? pool)
    {
        var ctx = new RuleChainCtx { _pool = pool };
        if (def.Info.Id.Length > 0) ctx.Id = new(def.Info.Id, ComponentType.Chain);
        ctx.Build(config, aspects ?? AspectList.Empty, def);
        return ctx;
    }

    private void Build(Config config, AspectList aspects, RuleChain def)
    {
        foreach (var a in aspects.Of<IOnChainBeforeInitAspect>()) a.OnChainBeforeInit(config, def);
        var g = _g = new Graph { Definition = def, Config = config, Aspects = aspects, NodeAspects = NodeAspects.Split(aspects) };
        g.Lca = new(this);
        if (def.Info.Configuration is { } c) LoadVariables(g, c, config.SecretKey);
        InitNodes(g, def, config, aspects);
        g.HasEndNode = g.Nodes.Values.Any(n => n.Type == Keys.NodeTypeEnd);
        foreach (var item in def.Metadata.Connections ?? []) AddRoute(g, item.FromId, new(item.ToId), item.Type);
        foreach (var item in def.Metadata.RuleChainConnections ?? []) AddRoute(g, item.FromId, new(item.ToId, ComponentType.Chain), item.Type);

        var first = GetFirstNode();
        g.IsEmpty = first is null;
        g.Root = new DefaultRuleContext(Context.Background, config, this, null, first ?? RuleNodeCtx.Placeholder(config, this), config.Pool, null, _pool);
    }

    /// <summary>The chain's vars, and its secrets decrypted with the secret key (a value that does not decrypt is kept as is).</summary>
    private static void LoadVariables(Graph g, Configuration c, string secretKey)
    {
        g.Vars = Str.ToStringMap(c.GetValueOrDefault(Keys.Vars));
        g.Secrets = Str.ToStringMap(c.GetValueOrDefault(Keys.Secrets)).ToDictionary(p => p.Key, p => Decrypt(p.Value, secretKey));
    }

    private static string Decrypt(string value, string secretKey)
    {
        try { return AesUtil.Decrypt(value, secretKey); }
        catch (RuleGoException) { return value; }
    }

    /// <summary>Every node in definition order (unnamed ones become node0, node1...). One failing releases the ones already made.</summary>
    private void InitNodes(Graph g, RuleChain def, Config config, AspectList aspects)
    {
        try
        {
            foreach (var (index, item) in (def.Metadata.Nodes ?? []).Index())
            {
                if (item.Id.Length == 0) item.Id = $"node{index}";
                var id = new RuleNodeId(item.Id);
                g.NodeIds.Add(id);
                g.Nodes[id] = RuleNodeCtx.Init(config, this, aspects, item);
            }
        }
        catch
        {
            DestroyAll(g.Nodes.Values, config.Logger);
            throw;
        }
    }

    private static void DestroyAll(IEnumerable<INodeCtx> nodes, ILogger? logger)
    {
        foreach (var n in nodes)
        {
            try { n.Destroy(); }
            catch (Exception e) { logger?.Error($"Node.Destroy() failed: {e.Message}"); }
        }
    }

    private static void AddRoute(Graph g, string from, RuleNodeId to, string relation)
    {
        var src = new RuleNodeId(from);
        (g.Routes.TryGetValue(src, out var routes) ? routes : g.Routes[src] = []).Add(new(src, to, relation));
        (g.Parents.TryGetValue(to, out var parents) ? parents : g.Parents[to] = []).Add(src);
    }

    private Graph G => Volatile.Read(ref _g);

    internal DefaultRuleContext Root => G.Root!;
    internal NodeAspects NodeAspects => G.NodeAspects;
    internal bool IsEmpty => G.IsEmpty;
    public Config Config => G.Config;
    public AspectList Aspects => G.Aspects;
    public RuleChain Definition => G.Definition;
    public Dictionary<string, string> Vars => G.Vars;
    public Dictionary<string, string> Secrets => G.Secrets;
    public bool HasEndNode => G.HasEndNode;
    public bool IsDebugMode => G.Definition.Info.DebugMode;
    public IResourceLookup Resources => _resources;
    public IResourceRegistry ResourceRegistry => _resources;
    public string Type => "ruleChain";
    public INode New() => throw new NotSupportedException("not support this method");
    public void Init(Config ruleConfig, Configuration configuration) { }
    public RuleNodeId GetNodeId() => Id;
    public string Dsl() => G.Config.Parser!.EncodeRuleChain(G.Definition);
    public IRuleEnginePool GetRuleEnginePool() => _pool ?? RuleEnginePool.Default;
    public void SetRuleEnginePool(IRuleEnginePool pool) => _pool = pool;
    public IReadOnlyList<string> GetReferencedNodes() { var g = G; lock (_lock) return [.. g.Referenced]; }
    public IReadOnlyList<string>? GetNodeDependencies(string nodeId) { var g = G; lock (_lock) return g.Dependencies.TryGetValue(nodeId, out var d) ? [.. d] : null; }

    public void AddNodeDependency(string nodeId, string dependentNodeId)
    {
        lock (_lock)
        {
            var g = _g;
            var deps = g.Dependencies.TryGetValue(nodeId, out var d) ? d : g.Dependencies[nodeId] = [];
            if (deps.Contains(dependentNodeId)) return;
            deps.Add(dependentNodeId);
            if (!g.Referenced.Contains(dependentNodeId)) g.Referenced.Add(dependentNodeId);
        }
    }

    public INodeCtx? GetNodeById(RuleNodeId nodeId) => Find(G, nodeId);

    private INodeCtx? Find(Graph g, RuleNodeId id) =>
        id.Type == ComponentType.Chain ? GetRuleEnginePool().Get(id.Id)?.RootRuleChainCtx : g.Nodes.GetValueOrDefault(id);

    public INodeCtx? GetNodeByIndex(int index) { var g = G; return index >= 0 && index < g.NodeIds.Count ? Find(g, g.NodeIds[index]) : null; }
    public INodeCtx? GetFirstNode() => GetNodeByIndex(G.Definition.Metadata.FirstNodeIndex);
    public IReadOnlyList<RuleNodeRelation>? GetNodeRoutes(RuleNodeId id) => G.Routes.GetValueOrDefault(id);
    public IReadOnlyList<RuleNodeId>? GetParentNodeIds(RuleNodeId id) => G.Parents.GetValueOrDefault(id);
    public RuleNodeId? GetLca(RuleNodeId id) => G.Lca!.GetLca(id);
    public RuleNodeId? GetLcaOfNodes(IReadOnlyList<RuleNodeId> ids) => G.Lca!.GetLcaOfNodes(ids);

    public INodeCtx[] GetNextNodes(RuleNodeId id, string relationType)
    {
        var g = G;
        if (g.RelationCache.TryGetValue((id, relationType), out var cached)) return cached;
        var next = g.Routes.TryGetValue(id, out var routes)
            ? routes.Where(r => r.RelationType == relationType).Select(r => Find(g, r.OutId)).OfType<INodeCtx>().ToArray()
            : [];
        return g.RelationCache[(id, relationType)] = next;
    }

    /// <summary>For each expected parent, the join nodes upstream of it.</summary>
    internal Dictionary<string, List<string>> JoinAncestors(string joinNodeId, IEnumerable<string> parentIds) =>
        G.JoinAncestors.GetOrAdd(joinNodeId, _ =>
        {
            var result = new Dictionary<string, List<string>>();
            foreach (var id in parentIds)
                if (JoinAncestorsOf(new(id)) is { Count: > 0 } joins) result[id] = joins;
            return result;
        });

    private List<string> JoinAncestorsOf(RuleNodeId id) =>
        [.. Reachable(id, n => GetParentNodeIds(n) ?? []).Where(p => p != id && GetNodeById(p)?.Type == "join").Select(p => p.Id)];

    public bool HasEndDescendant(RuleNodeId start) =>
        Reachable(start, n => (GetNodeRoutes(n) ?? []).Select(r => r.OutId)).Any(id => GetNodeById(id) is var node
            && (node?.Type == Keys.NodeTypeEnd || node is RuleChainCtx { HasEndNode: true }));

    /// <summary>Every node reachable from <paramref name="start"/> through <paramref name="next"/>, breadth first, each once (start too, if a path leads back to it).</summary>
    private static IEnumerable<RuleNodeId> Reachable(RuleNodeId start, Func<RuleNodeId, IEnumerable<RuleNodeId>> next)
    {
        var visited = new HashSet<RuleNodeId>();
        var queue = new Queue<RuleNodeId>([start]);
        while (queue.TryDequeue(out var cur))
            foreach (var n in next(cur))
            {
                if (!visited.Add(n)) continue;
                yield return n;
                queue.Enqueue(n);
            }
    }

    public Dictionary<string, StatusInfo> Statuses()
    {
        var g = G;
        var result = new Dictionary<string, StatusInfo>();
        void Add(string id, object? o) { if (o is IConnectionStatus s && s.ConnectionStatus() is { Status: not NodeStatus.None } info) result[id] = info; }
        foreach (var id in g.NodeIds) Add(id.Id, (Find(g, id) as RuleNodeCtx)?.Node);
        foreach (var ep in g.Definition.Metadata.Endpoints ?? [])
            if (_resources.TryLookup(ep.Id, out var inst)) Add(ep.Id, inst);
        return result;
    }

    public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => new(ctx.TellFlow(Id.Id, msg));

    private static void Guard(Config config, string what, Action action)
    {
        try { action(); }
        catch (Exception e) { config.Logger?.Error($"{what} failed: {e}"); }
    }

    private void Teardown(Graph g)
    {
        foreach (var n in g.Nodes.Values) Guard(g.Config, "Node.Destroy()", n.Destroy);
        foreach (var a in g.Aspects.Of<IOnDestroyAspect>()) Guard(g.Config, "OnDestroy aspect", () => a.OnDestroy(this));
    }

    public void Destroy() => Teardown(G);

    public void SetConfigAndAspects(Config config, AspectList aspects) => (_nextConfig, _nextAspects) = (config, aspects);
    private Config? _nextConfig;
    private AspectList? _nextAspects;

    public void ReloadSelf(string def) => ReloadSelf(G.Config.Parser!.DecodeRuleChain(def));

    public void ReloadSelf(RuleChain def)
    {
        if (def.Info.Disabled) throw Errors.EngineDisabled;
        var old = G;
        var config = _nextConfig ?? old.Config;
        var aspects = _nextAspects ?? old.Aspects;
        try { Build(config, aspects, def); }
        catch { Volatile.Write(ref _g, old); throw; }
        // The id stays stable across reloads: pools, caches and aspects key on it.
        if (Id.Id.Length == 0) Id = new(def.Info.Id, ComponentType.Chain);
        Teardown(old);
        foreach (var a in aspects.Of<IOnReloadAspect>()) Guard(config, "OnReload aspect", () => a.OnReload(this, this));
    }

    public void ReloadChild(RuleNodeId nodeId, string def)
    {
        if (GetNodeById(nodeId) is not { } node) return;
        Exception? err = null;
        try { node.ReloadSelf(def); } catch (Exception e) { err = e; }
        foreach (var a in G.Aspects.Of<IOnReloadAspect>()) a.OnReload(this, node);
        if (err is not null) throw err;
    }
}
