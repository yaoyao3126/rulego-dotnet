#:project ../../src/RuleGo/RuleGo.csproj
// Hot reloading: replace one node with ReloadChild, then the whole chain with ReloadSelf, while the engine keeps running.
// Port of examples/hot_loading/hot_loading.go.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
var metaData = new Metadata { ["productType"] = "test01" };

var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));

var msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("处理结果=====");
    Console.WriteLine($"{Show(msg)} {err?.Message}");
}));

ruleEngine.ReloadChild("s1", S1Node);
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("更新s1节点后，处理结果=====");
    Console.WriteLine($"{Show(msg)} {err?.Message}");
}));

ruleEngine.ReloadSelf(ChainJsonFile2, Options.WithConfig(config));
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("更新规则链后，处理结果=====");
    Console.WriteLine($"{Show(msg)} {err?.Message}");
}));

partial class Program
{
    static string Show(RuleMsg m) => $"{{id={m.Id} type={m.Type} dataType={m.DataType} data={m.GetData()} metadata={GoJson.Serialize(m.Metadata.Values())}}}";

    const string S1Node = """
        {
          "id": "s1",
          "type": "jsTransform",
          "name": "转换",
          "debugMode": true,
          "configuration": {
            "jsScript": "metadata['name']='updateTest01';\n metadata['index']=33;\n msg['addField']='updateAddValue1'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
          }
        }
        """;

    const string ChainJsonFile1 = """
        {
          "ruleChain": {
            "name": "测试规则链",
            "root": false,
            "debugMode": false
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "jsTransform",
                "name": "转换",
                "debugMode": true,
                "configuration": {
                  "jsScript": "metadata['name']='test01';\n metadata['index']=11;\n msg['addField']='addValue1'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              }
            ],
            "connections": []
          }
        }
        """;

    const string ChainJsonFile2 = """
        {
          "ruleChain": {
            "name": "测试规则链",
            "root": false,
            "debugMode": false
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "jsTransform",
                "name": "转换",
                "debugMode": true,
                "configuration": {
                  "jsScript": "metadata['name']='test02';\n metadata['index']=22;\n msg['addField']='addValue2'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              },
              {
                "id": "s2",
                "type": "restApiCall",
                "name": "推送数据",
                "debugMode": true,
                "configuration": {
                  "restEndpointUrlPattern": "http://192.168.136.26:9099/api/msg",
                  "requestMethod": "POST",
                  "maxParallelRequestsCount": 200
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
