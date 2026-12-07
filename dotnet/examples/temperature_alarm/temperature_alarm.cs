#:project ../../src/RuleGo/RuleGo.csproj
// Filters on temperature: normal readings are logged, high ones are pushed as an alarm (failures are logged).
// Port of examples/temperature_alarm/temperature_alarm.go. Point restEndpointUrlPattern at a service you run.
using RuleGo;
using RuleGo.Types;

var config = Rules.NewConfig();
var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var metaData = new Metadata { ["productType"] = "productType01" };
await Task.WhenAll(
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE", DataTypes.Json, metaData, """{"temperature":35}""")),
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE", DataTypes.Json, metaData, """{"temperature":65}""")));

partial class Program
{
    const string ChainJsonFile = """
        {
          "ruleChain": {
            "id": "rule01",
            "name": "rule01",
            "root": true
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "jsFilter",
                "name": "过滤",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return msg.temperature>50;"
                }
              },
              {
                "id": "s2",
                "type": "restApiCall",
                "name": "推送告警",
                "debugMode": true,
                "configuration": {
                  "restEndpointUrlPattern": "http://192.168.136.26:9099/api/msg/err",
                  "requestMethod": "POST",
                  "maxParallelRequestsCount": 200
                }
              },
              {
                "id": "s3",
                "type": "log",
                "name": "温度正常，记录日志",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return '温度正常。\\n Incoming message:\\n' + JSON.stringify(msg) + '\\nIncoming metadata:\\n' + JSON.stringify(metadata);"
                }
              },
              {
                "id": "s4",
                "type": "log",
                "name": "温度异常，记录推送告警结果",
                "debugMode": true,
                "configuration": {
                  "jsScript": "return '温度异常，记录推送异常日志。\\n Incoming message:\\n' + JSON.stringify(msg) + '\\nIncoming metadata:\\n' + JSON.stringify(metadata);"
                }
              }
            ],
            "connections": [
              {
                "fromId": "s1",
                "toId": "s2",
                "type": "True"
              },
              {
                "fromId": "s1",
                "toId": "s3",
                "type": "False"
              },
              {
                "fromId": "s2",
                "toId": "s4",
                "type": "Failure"
              }
            ]
          }
        }
        """;
}
