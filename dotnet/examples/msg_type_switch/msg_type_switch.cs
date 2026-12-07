#:project ../../src/RuleGo/RuleGo.csproj
// Routes messages by msgType: TEST_MSG_TYPE1 goes to s2 and s3, TEST_MSG_TYPE2 to s4, TEST_MSG_TYPE3 nowhere.
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJson, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "test01" };
await Task.WhenAll(
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""")),
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE2", DataTypes.Json, metaData, """{"temperature":41}""")),
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE3", DataTypes.Json, metaData, """{"temperature":41}""")));

partial class Program
{
    const string ChainJson = """
        {
          "ruleChain": { "id": "rule01", "name": "测试规则链-msgTypeSwitch", "root": true },
          "metadata": {
            "nodes": [
              { "id": "s1", "type": "msgTypeSwitch", "name": "过滤", "debugMode": true },
              { "id": "s2", "type": "log", "name": "记录日志1", "debugMode": true,
                "configuration": { "jsScript": "return 'handle msgType='+ msgType+':s2';" } },
              { "id": "s3", "type": "log", "name": "记录日志2", "debugMode": true,
                "configuration": { "jsScript": "return 'handle msgType='+ msgType+':s3';" } },
              { "id": "s4", "type": "log", "name": "记录日志3", "debugMode": true,
                "configuration": { "jsScript": "return 'handle msgType='+ msgType+':s4';" } }
            ],
            "connections": [
              { "fromId": "s1", "toId": "s2", "type": "TEST_MSG_TYPE1" },
              { "fromId": "s1", "toId": "s3", "type": "TEST_MSG_TYPE1" },
              { "fromId": "s1", "toId": "s4", "type": "TEST_MSG_TYPE2" }
            ]
          }
        }
        """;
}
