using RuleGo.Endpoints;
namespace RuleGo.Aspects;

/// <summary>Starts, reloads and stops the endpoints declared in a chain's DSL, and exposes them as chain resources.</summary>
public sealed class EndpointAspect : IOnCreatedAspect, IOnReloadAspect, IOnDestroyAspect
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IDynamicEndpoint> _endpoints = [];

    public int Order => 900;
    public IAspect New() => new EndpointAspect();

    public void OnCreated(INodeCtx chainCtx) { if (chainCtx is IChainCtx chain) Apply(chain); }

    public void OnReload(INodeCtx parentCtx, INodeCtx ctx) { if (ctx is IChainCtx chain) Apply(chain); }

    public void OnDestroy(INodeCtx chainCtx)
    {
        lock (_lock)
        {
            foreach (var (id, ep) in _endpoints)
            {
                (chainCtx as IChainCtx)?.ResourceRegistry.Unregister(id);
                ep.Destroy();
            }
            _endpoints.Clear();
        }
    }

    /// <summary>
    /// Creates one endpoint of the chain with its routes deferred: routes without a target go to this chain, an
    /// unnamed endpoint gets a generated id, and its resource is registered with the chain.
    /// </summary>
    private DynamicEndpoint Register(IChainCtx chain, EndpointDsl def)
    {
        Expand(chain, def);
        foreach (var r in def.Routers ?? []) if (r.To.Path.Length == 0) r.To.Path = chain.GetNodeId().Id;
        var ep = DynamicEndpoint.FromDef(def, e => Bind(e, chain));
        if (ep.Id.Length == 0)
        {
            def.Id = Guid.NewGuid().ToString();
            ep.SetId(def.Id);
        }
        _endpoints[ep.Id] = ep;
        if (ep.Target is { } target) chain.ResourceRegistry.Register(ep.Id, target);
        return ep;
    }

    private static void Bind(IDynamicEndpoint e, IChainCtx chain)
    {
        e.Config = chain.Config;
        e.RouterOptions = r => { r.RuleEnginePool = chain.GetRuleEnginePool(); r.Config = chain.Config; };
        e.RuleChain = chain.Definition;
        e.ChainCtx = chain;
        e.DeferredRouters = true;
    }

    private void Release(IChainCtx chain, IDynamicEndpoint ep)
    {
        chain.ResourceRegistry.Unregister(ep.Id);
        _endpoints.Remove(ep.Id);
        ep.Destroy();
    }

    private void Apply(IChainCtx chain)
    {
        var defs = chain.Definition.Metadata.Endpoints ?? [];
        if (!chain.Config.EndpointEnabled || defs.Count == 0) return;
        lock (_lock)
        {
            var created = new List<IDynamicEndpoint>();
            try
            {
                // Register every endpoint before routes are applied, so ref:// between endpoints resolves in any order.
                foreach (var def in defs) created.Add(Register(chain, def));
                foreach (var ep in created) ep.ApplyRouters();
                foreach (var ep in created) ep.StartAsync().GetAwaiter().GetResult();
            }
            catch
            {
                foreach (var ep in created) Release(chain, ep);
                throw;
            }
        }
    }

    private static void Expand(IChainCtx chain, EndpointDsl def)
    {
        var env = DslUtil.GetInitNodeEnv(chain.Config, chain.Definition);
        string S(string s) => Template.Replace(s, env);
        Configuration? C(Configuration? c) => c is null ? null : new(c.Select(p => KeyValuePair.Create<string, object?>(p.Key, p.Value is string s ? S(s) : p.Value)));
        def.Configuration = C(def.Configuration);
        def.Processors = def.Processors?.ConvertAll(S);
        foreach (var r in def.Routers ?? [])
        {
            r.Params = r.Params?.ConvertAll(p => p is string s ? S(s) : p);
            (r.From.Path, r.From.Configuration, r.From.Processors) = (S(r.From.Path), C(r.From.Configuration), r.From.Processors?.ConvertAll(S));
            (r.To.Path, r.To.Configuration, r.To.Processors) = (S(r.To.Path), C(r.To.Configuration), r.To.Processors?.ConvertAll(S));
        }
    }
}
