#:project ../../src/RuleGo/RuleGo.csproj
// Registers two custom components and shares values between them through the message context.
// Port of examples/custom_component (custom_component.go, upper_node.go, time_node.go).
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

Rules.Registry.Register(new UpperNode());
Rules.Registry.Register(new TimeNode());

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
var msg = RuleMsg.New("TEST_MSG_TYPE", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg,
    Options.WithContext(Context.Background.WithValue(Shared.ShareKey, Shared.ShareValue)),
    Options.OnEnd((ctx, msg, err, _) => Console.WriteLine($"{msg.GetData()} {GoJson.Serialize(msg.Metadata.Values())}")));

static class Shared
{
    public const string ShareKey = "shareKey", ShareValue = "shareValue";
    public const string AddShareKey = "addShareKey", AddShareValue = "addShareValue";
}

/// <summary>Upper-cases the data and adds a value to the context that the next node reads.</summary>
sealed class UpperNode : NodeBase
{
    public override string Type => "test/upper";
    public override INode New() => new UpperNode();

    protected override void OnMsg(IRuleContext ctx, RuleMsg msg)
    {
        msg.SetData(msg.GetData().ToUpperInvariant());
        if (ctx.Context.Value(Shared.ShareKey) is string v) msg.Metadata[Shared.ShareKey] = v;
        ctx.Context = ctx.Context.WithValue(Shared.AddShareKey, Shared.AddShareValue);
        _ = ctx.TellSuccess(msg);
    }
}

/// <summary>Stamps the time, and copies both context values into the metadata.</summary>
sealed class TimeNode : NodeBase
{
    public override string Type => "test/time";
    public override INode New() => new TimeNode();

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        msg.Metadata["timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
        if (ctx.Context.Value(Shared.ShareKey) is string v1) msg.Metadata[Shared.ShareKey] = v1;
        if (ctx.Context.Value(Shared.AddShareKey) is string v2) msg.Metadata[Shared.AddShareKey] = v2;
        await ctx.TellSuccess(msg);
    }
}

partial class Program
{
    const string ChainJsonFile = """
        {
          "ruleChain": {
            "id": "rule01",
            "name": "测试数据共享规则链"
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "test/upper",
                "name": "test upper",
                "debugMode": false
              },
              {
                "id": "s2",
                "type": "test/time",
                "name": "add time",
                "debugMode": false
              }
            ],
            "connections": [
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "Success"
              }
            ]
          }
        }
        """;
}
