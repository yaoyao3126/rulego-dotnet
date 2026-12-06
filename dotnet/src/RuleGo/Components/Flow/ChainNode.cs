namespace RuleGo.Components.Flow;

public sealed class ChainNodeConfiguration
{
    [Field("Target Chain ID", "Sub-rule chain ID to execute. Format: {chainId} or {chainId}:{nodeId} to start from a specific node. Supports ${msg.x}/${metadata.x}/${global.x}/${vars.x} dynamic values",
        Required = true, Component = """{"type":"RuleChainSelector","nodePicker":true}""")]
    public string TargetId { get; set; } = "";
    [Field("Extend", "true=forward each sub-chain output directly, false=merge all outputs into single result")] public bool Extend { get; set; }
}

public sealed class ChainNode : NodeBase, IDesc
{
    private Template? _target;
    public ChainNodeConfiguration Config { get; } = new();
    public override string Type => "flow";
    public override INode New() => new ChainNode();
    public string Desc => "Execute a sub-rule chain by targetId. Format: {chainId} or {chainId}:{nodeId} to start from a specific node. targetId supports ${msg.x}/${metadata.x}/${global.x}/${vars.x} dynamic values. extend=true forwards each output directly, false merges all outputs. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.TargetId.Length == 0) return;
        _target = Template.Create(Config.TargetId);
        if (!_target.HasVar) ParseTarget(Config.TargetId.Trim());
    }

    private static (string Chain, string Node) ParseTarget(string target) => target.Split(':') switch
    {
        [var chain] => (chain, ""),
        [var c, var n] when c.Trim().Length > 0 && n.Trim().Length > 0 => (c.Trim(), n.Trim()),
        _ => throw new RuleGoException("invalid targetId format, expected 'chainId' or 'chainId:nodeId'"),
    };

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        string chain, node;
        try
        {
            var target = _target is { HasVar: true } ? Str.ToString(_target.Execute(NodeUtils.GetEnvAndMetadata(ctx, msg))) : Config.TargetId;
            (chain, node) = ParseTarget(target.Trim());
        }
        catch (RuleGoException e) { await ctx.TellFailure(msg, e); return; }
        List<RuleContextOption> opts = [Options.WithContext(ctx.Context)];
        if (node.Length > 0) opts.Add(Options.StartNode(node));
        if (Config.Extend)
        {
            opts.Add(Options.OnEnd((_, m, err, relation) => { if (err is not null) ctx.TellFailure(m, err); else ctx.TellNext(m, relation); }));
            await ctx.TellFlow(chain, msg, [.. opts]);
            return;
        }
        await ctx.TellFlow(chain, msg, [.. opts, .. Merge(ctx, msg)]);
    }

    private static RuleContextOption[] Merge(IRuleContext ctx, RuleMsg msg)
    {
        var wrapper = msg.Copy();
        var results = new List<WrapperMsg>();
        var gate = new Lock();
        var relationType = RelationTypes.Success;
        Exception? error = null;
        return
        [
            Options.OnEnd((c, m, err, relation) =>
            {
                lock (gate)
                {
                    if (err is null) m.Metadata.ForEach((k, v) => { wrapper.Metadata.PutValue(k, v); return true; });
                    if (relation == RelationTypes.Failure) (relationType, error) = (relation, err);
                    m.Metadata.Clear();
                    results.Add(new(m, err?.Message ?? "", c?.GetSelfId() ?? ""));
                }
            }),
            Options.OnAllNodeCompleted(() =>
            {
                lock (gate)
                {
                    wrapper.DataType = DataTypes.Json;
                    wrapper.SetData(GoJson.Serialize(results.Count == 0 ? null : results));
                }
                if (relationType == RelationTypes.Failure) ctx.TellFailure(wrapper, error); else ctx.TellSuccess(wrapper);
            }),
        ];
    }
}
