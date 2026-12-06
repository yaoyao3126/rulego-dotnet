namespace RuleGo.Components;

/// <summary>Prototypes of every builtin component.</summary>
public static class Builtins
{
    public static ComponentSlice Action { get; } = new();
    public static ComponentSlice Filter { get; } = new();
    public static ComponentSlice Transform { get; } = new();
    public static ComponentSlice Common { get; } = new();
    public static ComponentSlice Flow { get; } = new();
    public static ComponentSlice External { get; } = new();

    static Builtins()
    {
        Action.Add(new global::RuleGo.Components.Action.DelayNode(), new global::RuleGo.Components.Action.ExecCommandNode(), new global::RuleGo.Components.Action.FunctionsNode(), new global::RuleGo.Components.Action.LogNode(), new global::RuleGo.Components.Action.FetchNodeOutputNode());
        Filter.Add(new global::RuleGo.Components.Filter.ExprFilterNode(), new global::RuleGo.Components.Filter.FieldFilterNode(), new global::RuleGo.Components.Filter.GroupFilterNode(), new global::RuleGo.Components.Filter.JsFilterNode(), new global::RuleGo.Components.Filter.JsSwitchNode(),
            new global::RuleGo.Components.Filter.MsgTypeSwitchNode(), new global::RuleGo.Components.Common.SwitchNode(), new global::RuleGo.Components.Common.InclusiveNode());
        Transform.Add(new global::RuleGo.Components.Transform.ExprTransformNode(), new global::RuleGo.Components.Transform.JsTransformNode(), new global::RuleGo.Components.Transform.MetadataTransformNode(), new global::RuleGo.Components.Transform.TemplateNode());
        Common.Add(new global::RuleGo.Components.Common.BreakNode(), new global::RuleGo.Components.Common.CommentNode(), new global::RuleGo.Components.Common.EndNode(), new global::RuleGo.Components.Common.ForkNode(), new global::RuleGo.Components.Common.ForNode(), new global::RuleGo.Components.Common.GroupActionNode(),
            new global::RuleGo.Components.Common.JoinNode(), new global::RuleGo.Components.Common.RefNode(), new global::RuleGo.Components.Common.WhileNode());
        External.Add(new global::RuleGo.Components.External.CacheGetNode(), new global::RuleGo.Components.External.CacheSetNode(), new global::RuleGo.Components.External.CacheDeleteNode(), new global::RuleGo.Components.External.RestApiCallNode(),
            new global::RuleGo.Components.External.DbClientNode(), new global::RuleGo.Components.External.MqttClientNode(), new global::RuleGo.Components.External.NetNode(), new global::RuleGo.Components.External.SendEmailNode(), new global::RuleGo.Components.External.SshNode(), new global::RuleGo.Components.External.WsNode());
        Flow.Add(new global::RuleGo.Components.Flow.ChainNode());
    }

    public static IEnumerable<INode> All => [.. Action.Components(), .. Filter.Components(), .. Transform.Components(), .. External.Components(), .. Flow.Components(), .. Common.Components()];
}
