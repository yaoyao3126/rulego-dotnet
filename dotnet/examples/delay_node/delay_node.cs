#:project ../../src/RuleGo/RuleGo.csproj
// The delay node holds msg1 for a second; msg2 overflows maxPendingMsgs=1 and leaves through Failure at once.
// Port of examples/delay_node/delay_node.go.
using System.Diagnostics;
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
var msg1 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
Console.WriteLine("msg1 id=" + msg1.Id);

var start = Stopwatch.StartNew();
var first = ruleEngine.OnMsgAndWaitAsync(msg1, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("用时:" + start.Elapsed);
    if (start.Elapsed < TimeSpan.FromSeconds(1))
    {
        Console.Error.WriteLine("延迟组件不生效");
        Environment.Exit(1);
    }
}));

await Task.Delay(200);
var msg2 = RuleMsg.New("TEST_MSG_TYPE2", DataTypes.Json, metaData, """{"temperature":42}""");
ruleEngine.OnMsg(msg2);

await first;

partial class Program
{
    const string ChainJsonFile1 = """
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
                "type": "delay",
                "name": "执行延迟组件",
                "configuration": {
                  "periodInSeconds": 1,
                  "maxPendingMsgs": 1
                }
              },
              {
                "id": "s2",
                "type": "log",
                "name": "打印结果",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return '日志打印：\\n'+JSON.stringify(msg)+'\\n'+msgType+'\\n';"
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
                "fromId": "s1",
                "toId": "s2",
                "type": "Failure"
              }
            ]
          }
        }
        """;
}
