using RuleGo.Components;
using RuleGo.Endpoints;
namespace RuleGo.Engine;

/// <summary>Shared connection resources addressable as ref://id from any chain.</summary>
public sealed class NodePool(Config? config = null) : INodePool
{
    private readonly ConcurrentDictionary<string, SharedCtx> _entries = new();
    private readonly ConcurrentDictionary<string, SharedCtx> _aliases = new();

    public static readonly RuleGoException NotImplementedError = new("not SharedNode");
    public static NodePool Default { get; } = new();
    public Config Config { get; set; } = config ?? RuleEngine.NewConfig();
    public IEnumerable<KeyValuePair<string, ISharedNodeCtx>> Entries => _entries.Select(p => KeyValuePair.Create(p.Key, (ISharedNodeCtx)p.Value));

    private sealed class SharedCtx(RuleNodeCtx? node, IEndpoint? endpoint) : ISharedNodeCtx
    {
        public bool IsEndpoint => endpoint is not null;
        private IEndpoint? Inner => endpoint is IDynamicEndpoint d ? d.Target : endpoint;
        public ISharedNode? Shared => (endpoint is not null ? Inner : node?.Node) as ISharedNode;
        private ISharedNode Existing => Shared ?? throw new RuleGoException("node is nil");
        public object? GetInstance() => Existing.GetInstance();
        public ValueTask<object?> GetInstanceAsync() => Existing.GetInstanceAsync();
        public object? GetNode() => (object?)endpoint ?? node?.Node;
        public string Type => Shared?.Type ?? "";
        public INode New() => Shared!.New();
        public void Init(Config c, Configuration cfg) => Shared!.Init(c, cfg);
        public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg) => node?.OnMsgAsync(ctx, msg) ?? ValueTask.CompletedTask;
        public Config Config => node?.Config ?? (endpoint as INodeCtx)?.Config ?? new();
        public bool IsDebugMode => node?.IsDebugMode ?? false;
        public RuleNodeId GetNodeId() => endpoint is not null ? new(endpoint.Id, ComponentType.Endpoint) : node?.GetNodeId() ?? default;
        public INodeCtx? GetNodeById(RuleNodeId id) => null;
        public string Dsl() => endpoint switch
        {
            IDynamicEndpoint d => d.Dsl(),
            { } e => GoJson.Serialize(new RuleNode { Id = e.Id, Name = e.Id, Type = e.Type }),
            null => node?.Dsl() ?? "",
        };
        public void ReloadSelf(string def)
        {
            if (endpoint is IDynamicEndpoint d) d.Reload(def, e => e.Restart = true);
            else if (endpoint is not null) throw new RuleGoException("endpoint does not support reload");
            else (node ?? throw new RuleGoException("RuleNodeCtx is nil")).ReloadSelf(def);
        }
        public void Destroy() { if (endpoint is not null) endpoint.Destroy(); else node?.Destroy(); }
        public string RefTarget => (endpoint is not null ? Inner : GetNode()) is IBorrower { RefTarget: var t } ? NodeUtils.GetInstanceId(t) : "";
    }

    public INodePool Load(string dsl) => LoadFromRuleChain(Config.Parser!.DecodeRuleChain(dsl));

    public INodePool LoadFromRuleChain(RuleChain def)
    {
        foreach (var e in def.Metadata.Endpoints ?? []) if (!_entries.ContainsKey(e.Id)) NewFromEndpoint(e);
        foreach (var n in def.Metadata.Nodes ?? []) if (!_entries.ContainsKey(n.Id)) NewFromRuleNode(n);
        return this;
    }

    private void CheckId(string id) { if (Get(id) is not null) throw new RuleGoException($"duplicate node id:{id}"); }

    private SharedCtx Store(string id, SharedCtx ctx)
    {
        try
        {
            if (ctx.Shared is null) throw NotImplementedError;
            ValidateCycle(ctx, id);
            if (!_entries.TryAdd(id, ctx)) throw new RuleGoException($"duplicate node id:{id}");
            return ctx;
        }
        catch { ctx.Destroy(); throw; }
    }

    public ISharedNodeCtx NewFromEndpoint(EndpointDsl def)
    {
        CheckId(def.Id);
        // Routes belong to the chains that borrow the endpoint, not to the shared resource.
        var ep = DynamicEndpoint.FromDef(new EndpointDsl { Id = def.Id, Type = def.Type, Name = def.Name, DebugMode = def.DebugMode, Configuration = def.Configuration, AdditionalInfo = def.AdditionalInfo }, e => e.Restart = true);
        return Store(ep.Id, new(null, ep));
    }

    public ISharedNodeCtx NewFromRuleNode(RuleNode def)
    {
        CheckId(def.Id);
        return Store(def.Id, new(RuleNodeCtx.Init(Config, null, null, def, netResource: true), null));
    }

    public ISharedNodeCtx AddNode(INode? node)
    {
        var (id, ctx) = node switch
        {
            null => throw new RuleGoException("node is nil"),
            IEndpoint e => (e.Id, new SharedCtx(null, e)),
            RuleNodeCtx n => (n.GetNodeId().Id, new SharedCtx(n, null)),
            _ => throw new RuleGoException("node is not endpointApi.Endpoint or *engine.RuleNodeCtx"),
        };
        CheckId(id);
        if (ctx.Shared is null) throw NotImplementedError;
        ValidateCycle(ctx, id);
        _entries[id] = ctx;
        return ctx;
    }

    public ISharedNodeCtx AddNodeWithAlias(string alias, INode node)
    {
        if (alias.Length == 0) throw new RuleGoException("alias is empty");
        var ctx = AddNode(node);
        BindAlias((SharedCtx)ctx, alias);
        return ctx;
    }

    public void AddAlias(string id, params string[] aliases)
    {
        var ctx = Get(id) as SharedCtx ?? throw new RuleGoException($"node resource not found id={id}");
        foreach (var a in aliases) BindAlias(ctx, a);
    }

    private void BindAlias(SharedCtx ctx, string alias)
    {
        if (alias.Length == 0) throw new RuleGoException("alias is empty");
        if (alias == ctx.GetNodeId().Id) return;
        if (_entries.ContainsKey(alias)) throw new RuleGoException($"alias conflicts with node id:{alias}");
        if (!ReferenceEquals(_aliases.GetOrAdd(alias, ctx), ctx)) throw new RuleGoException($"alias already bound to another node:{alias}");
    }

    private void ValidateCycle(SharedCtx ctx, string id)
    {
        var seen = new HashSet<string> { id };
        for (var target = ctx.RefTarget; target.Length > 0; target = Lookup(target)?.RefTarget ?? "")
            if (!seen.Add(target)) throw new RuleGoException($"circular ref:// reference in node pool: {target}");
    }

    private SharedCtx? Lookup(string id) => _entries.GetValueOrDefault(id) ?? _aliases.GetValueOrDefault(id);
    public ISharedNodeCtx? Get(string id) => Lookup(id);
    public object? GetInstance(string id) => Existing(id).GetInstance();
    public ValueTask<object?> GetInstanceAsync(string id) => Existing(id).GetInstanceAsync();
    private SharedCtx Existing(string id) => Lookup(id) ?? throw new RuleGoException($"node resource not found id={id}");

    public bool TryLookup(string id, out object? resource)
    {
        try { resource = GetInstance(id); return true; }
        catch (Exception) { resource = null; return false; }
    }

    public void Del(string id)
    {
        if (Lookup(id) is not { } ctx) return;
        ctx.Destroy();
        _entries.TryRemove(ctx.GetNodeId().Id, out _);
        foreach (var (a, c) in _aliases) if (ReferenceEquals(c, ctx)) _aliases.TryRemove(a, out _);
    }

    public void Stop() { foreach (var id in _entries.Keys) Del(id); }
    public IReadOnlyList<ISharedNodeCtx> GetAll() => [.. _entries.Values];
    public IEnumerable<RuleNode> RuleNodeDefs => _entries.Values.Where(c => !c.IsEndpoint).Select(c => Config.Parser!.DecodeRuleNode(c.Dsl()));

    public Dictionary<string, List<RuleNode>> GetAllDef() =>
        _entries.Values.GroupBy(c => c.Type).ToDictionary(g => g.Key, g => g.Select(c => Config.Parser!.DecodeRuleNode(c.Dsl())).ToList());

    public Dictionary<string, StatusInfo> Statuses() => _entries
        .Select(p => (p.Key, Info: p.Value.GetNode() is IConnectionStatus s ? s.ConnectionStatus() : default))
        .Where(p => p.Info.Status != NodeStatus.None).ToDictionary(p => p.Key, p => p.Info);
}
