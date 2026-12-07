#:project ../../src/RuleGo/RuleGo.csproj
// groupFilter combines two jsFilter nodes, first with allMatches=false, then (after a reload) with allMatches=true.
// Port of examples/group_filter_node/group_filter_node.go.
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
var msg1 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41,"humidity":90}""");

Console.WriteLine("第一次执行，allMatches=false：");
await ruleEngine.OnMsgAndWaitAsync(msg1);

Console.WriteLine("第二次执行，allMatches=true：");
ruleEngine.ReloadSelf(ChainJsonFile1.Replace("\"allMatches\": false", "\"allMatches\": true"));
await ruleEngine.OnMsgAndWaitAsync(msg1);

Console.WriteLine("第三次次执行，allMatches=true：");
var msg2 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":51,"humidity":90}""");
await ruleEngine.OnMsgAndWaitAsync(msg2);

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
            "firstNodeIndex": 2,
            "nodes": [
              {
                "id": "s1",
                "type": "jsFilter",
                "name": "过滤1",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return msg.temperature > 50;"
                }
              },
              {
                "id": "s2",
                "type": "jsFilter",
                "name": "过滤2",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return msg.humidity > 80;"
                }
              },
              {
                "id": "group1",
                "type": "groupFilter",
                "name": "过滤组",
                "debugMode": true,
                "configuration": {
                  "allMatches": false,
                  "nodeIds": "s1,s2"
                }
              },
              {
                "id": "s3",
                "type": "log",
                "name": "记录日志",
                "debugMode": false,
                "configuration": {
                  "jsScript": "return 'call this node for True relation';"
                }
              },
              {
                "id": "s4",
                "type": "log",
                "name": "记录日志",
                "debugMode": false,
                "configuration": {
                  "jsScript": "return 'call this node for False relation';"
                }
              }
            ],
            "connections": [
              {
                "fromId": "group1",
                "toId": "s3",
                "type": "True"
              },
              {
                "fromId": "group1",
                "toId": "s4",
                "type": "False"
              }
            ]
          }
        }
        """;
}
