using RuleGo.Components;
namespace RuleGo.Engine;

/// <summary>A component whose implementation is a rule chain DSL. Node configuration becomes the chain's vars.</summary>
public sealed class DynamicNode(string componentType, string dsl) : INode, IComponentDef
{
    public static readonly RuleGoException RuleEnginePoolNil = new("rule engine pool is nil");
    public static readonly RuleGoException DslEmpty = new("dsl is empty");
    private RuleEngine? _engine;

    public string Type => componentType;
    public string Dsl => dsl;
    public INode New() => new DynamicNode(componentType, dsl);

    public void Init(Config ruleConfig, Configuration configuration)
    {
        var chain = NodeUtils.GetChainCtx(configuration) ?? throw RuleEnginePoolNil;
        if (dsl.Length == 0) throw DslEmpty;
        var def = ruleConfig.Parser!.DecodeRuleChain(dsl);
        var vars = new Dict();
        void Add(object? source) { if (source is Dict d) foreach (var (k, v) in d) vars[k] = v; }
        Add(def.Info.Configuration?.GetValueOrDefault(Keys.Vars));
        Add(chain.Definition.Info.Configuration?.GetValueOrDefault(Keys.Vars));
        foreach (var (k, v) in configuration) if (!k.StartsWith('$')) vars[k] = v;
        (def.Info.Configuration ??= [])[Keys.Vars] = vars;
        _engine = new($"{chain.GetNodeId().Id}#{NodeUtils.GetSelfDefinition(configuration).Id}", ruleConfig.Parser.EncodeRuleChain(def), Options.WithConfig(ruleConfig));
    }

    public ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (_engine is null) return new(ctx.TellFailure(msg, new RuleGoException("rule engine is nil")));
        List<RuleContextOption> opts = [Options.WithContext(ctx.Context)];
        if (ctx is DefaultRuleContext { IsDebugMode: true }) opts.Add(Options.DebugMode(true));
        opts.Add(Options.OnEnd((_, m, err, relation) => { if (err is not null) ctx.TellFailure(m, err); else ctx.TellNext(m, relation); }));
        _engine.OnMsg(msg, [.. opts]);
        return ValueTask.CompletedTask;
    }

    public void Destroy() => _engine?.StopAsync(Context.Background).GetAwaiter().GetResult();

    public ComponentForm Def()
    {
        RuleChain chain;
        try { chain = GoJson.Deserialize<RuleChain>(dsl); } catch (RuleGoException) { chain = new(); }
        string Info(string key, string fallback) => Str.ToString(chain.Info.GetAdditionalInfo(key)) is { Length: > 0 } v ? v : fallback;
        var schemaRaw = chain.Info.GetAdditionalInfo("inputSchema");
        List<ComponentFormField> fields;
        if (schemaRaw is not null)
        {
            var schema = new JsonSchema();
            try { Maps.Decode(schemaRaw, schema); } catch (RuleGoException) { }
            fields = ToFields(schema.Properties, schema.Required);
        }
        else fields = [.. DslUtil.ParseVars(Keys.Vars, chain).Select(v => new ComponentFormField { Name = v, Label = v, Type = "string", DefaultValue = "${vars." + v + "}", Rules = RequiredRules(), Required = true })];
        return new()
        {
            Type = componentType, Category = Info("category", "custom"), Label = chain.Info.Name, Desc = Info("description", ""), Icon = Info("icon", "custom-node"),
            Version = Info("version", ""), ComponentKind = ComponentKinds.Dynamic, Fields = fields,
            RelationTypes = chain.Info.GetAdditionalInfo("relationTypes") switch
            {
                string s => [.. s.Split(',')],
                List<string> { Count: > 0 } l => l,
                _ => [RelationTypes.Success, RelationTypes.Failure],
            },
        };
    }

    private static List<Dict> RequiredRules() => [new() { ["required"] = true, ["message"] = "This field is required" }];

    private static List<ComponentFormField> ToFields(Dictionary<string, FieldSchema>? props, List<string>? required) => [.. (props ?? []).Select(p =>
    {
        var req = required?.Contains(p.Key) ?? false;
        return new ComponentFormField
        {
            Name = p.Key, Label = p.Value.Title, Type = p.Value.Type, DefaultValue = p.Value.Default, Desc = p.Value.Description, Required = req,
            Rules = req ? RequiredRules() : null, Fields = p.Value is { Type: "object", Properties: not null } o ? ToFields(o.Properties, o.Required) : null,
        };
    })];
}
