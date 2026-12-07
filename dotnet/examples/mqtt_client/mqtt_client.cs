#:project ../../src/RuleGo/RuleGo.csproj
// Publishes transformed messages to an MQTT broker with the mqttClient node, then hot-reloads the chain to another broker.
// Port of examples/mqtt_client/mqtt_client.go. Needs a broker on 127.0.0.1:1883; after the reload it targets
// 127.0.0.1:1885, so messages 6-10 fail unless a second broker runs there.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
var metaData = new Metadata { ["productType"] = "test01" };

var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

await Task.WhenAll(Enumerable.Range(1, 5).Select(Send));

var updateChain = ChainJsonFile.Replace("127.0.0.1:1883", "127.0.0.1:1885");
try
{
    ruleEngine.ReloadSelf(updateChain, Options.WithConfig(config));
}
catch (Exception e)
{
    Console.WriteLine(e.Message);
}

await Task.WhenAll(Enumerable.Range(6, 5).Select(Send));

Task Send(int index) =>
    ruleEngine.OnMsgAndWaitAsync(RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, $$"""{"temperature":{{index}}}"""),
        Options.OnEnd((ctx, msg, err, _) =>
        {
            Console.WriteLine("msg处理结果=====");
            Console.WriteLine($"{Show(msg)} {err?.Message}");
        }));

partial class Program
{
    static string Show(RuleMsg m) => $"{{id={m.Id} type={m.Type} dataType={m.DataType} data={m.GetData()} metadata={GoJson.Serialize(m.Metadata.Values())}}}";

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
                "type": "jsTransform",
                "name": "转换",
                "configuration": {
                  "jsScript": "metadata['name']='test02';\n metadata['deviceId']='id01';\n msg['addField']='addValue2'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              },
              {
                "id": "s2",
                "type": "mqttClient",
                "name": "往mqtt Broker 推送数据",
                "configuration": {
                  "server": "127.0.0.1:1883",
                  "topic": "/device/msg/${deviceId}"
                }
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
