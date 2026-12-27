#:project ../../src/RuleGo/RuleGo.csproj
// Registers C# functions and calls them from functions nodes, including one picked by ${functionName}.
// Port of examples/functions_node/functions_node.go.
using RuleGo;
using RuleGo.Components.Action;
using RuleGo.Types;
using RuleGo.Utils;

FunctionsNode.Functions.Register("add", (ctx, msg) => ctx.TellSuccess(msg));
FunctionsNode.Functions.Register("filterMsg", (ctx, msg) =>
    ctx.TellNext(msg, msg.Type == "TEST_MSG_TYPE1" ? RelationTypes.True : RelationTypes.False));
FunctionsNode.Functions.Register("handleMsg", (ctx, msg) =>
{
    msg.SetData("""{"handleMsgAdd":"handleMsgAddValue"}""");
    ctx.TellSuccess(msg);
});

var config = Rules.NewConfig();
config.OnDebug = (chainId, flowType, nodeId, msg, relationType, err) =>
    config.Logger?.Info($"flowType={flowType},nodeId={nodeId},msgType={msg.Type},data={msg.GetData()},metaData={GoJson.Serialize(msg.Metadata.Values())},relationType={relationType},err={err?.Message}");

var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var metaData = new Metadata { ["postUrl"] = "http://127.0.0.1:8080/api/msg", ["functionName"] = "add" };
var msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
    Console.WriteLine($"执行结果 {msg.GetData()} {GoJson.Serialize(msg.Metadata.Values())} {err?.Message}")));

// OnDebug runs in the background, so its last lines can come after the chain has ended.
await Task.Delay(1000);

partial class Program
{
    const string ChainJsonFile = """
        {
          "ruleChain": {
            "id": "rule01",
            "name": "测试规则链",
            "root": true
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "functions",
                "name": "调用函数1",
                "debugMode": true,
                "configuration": {
                  "functionName": "add"
                }
              },
              {
                "id": "s2",
                "type": "functions",
                "name": "调用函数2",
                "debugMode": true,
                "configuration": {
                  "functionName": "filterMsg"
                }
              },
              {
                "id": "s3",
                "type": "functions",
                "name": "调用函数3",
                "debugMode": true,
                "configuration": {
                  "functionName": "handleMsg"
                }
              },
              {
                "id": "s4",
                "type": "functions",
                "name": "动态获取函数名",
                "debugMode": true,
                "configuration": {
                  "functionName": "${functionName}"
                }
              }
            ],
            "connections": [
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "Success"
              },
              {
                "fromId": "s2",
                "toId": "s3",
                "type": "True"
              },
              {
                "fromId": "s2",
                "toId": "s4",
                "type": "True"
              }
            ]
          }
        }
        """;
}
