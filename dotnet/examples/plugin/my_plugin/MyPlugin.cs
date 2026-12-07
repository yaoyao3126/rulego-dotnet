// The plugin side of examples/plugin: a class library exposing components through IPluginRegistry.
// Port of examples/plugin/my_plugin.go, which Go builds with -buildmode=plugin.
using RuleGo.Types;

namespace MyPlugin;

/// <summary>Found by the registry as the first public IPluginRegistry implementation in the assembly.</summary>
public sealed class MyPlugins : IPluginRegistry
{
    public void Init() { }
    public IReadOnlyList<INode> Components() => [new UpperNode(), new TimeNode(), new FilterNode()];
}

public sealed class UpperNode : NodeBase
{
    public override string Type => "test/upper";
    public override INode New() => new UpperNode();

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        msg.SetData(msg.GetData().ToUpperInvariant());
        await ctx.TellSuccess(msg);
    }
}

public sealed class TimeNode : NodeBase
{
    public override string Type => "test/time";
    public override INode New() => new TimeNode();

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        msg.Metadata["timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
        await ctx.TellSuccess(msg);
    }
}

/// <summary>Drops messages whose type or data type is in the comma-separated "blacklist" setting.</summary>
public sealed class FilterNode : NodeBase
{
    private HashSet<string> _blacklist = [];

    public override string Type => "test/filter";
    public override INode New() => new FilterNode();

    public override void Init(Config ruleConfig, Configuration configuration) =>
        _blacklist = [.. (configuration.GetValueOrDefault("blacklist") as string ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        if (_blacklist.Contains(msg.Type) || _blacklist.Contains(msg.DataType)) return;
        await ctx.TellSuccess(msg);
    }
}
