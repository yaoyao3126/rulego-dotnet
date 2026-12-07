#:project ../../src/RuleGo/RuleGo.csproj
// Two engines running jsTransform scripts; the second also pushes the result to a REST endpoint.
// Port of examples/js_transform/js_transform.go. Point restEndpointUrlPattern at a service you run.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
var metaData = new Metadata { ["productType"] = "test01" };

var ruleEngine = Rules.New("rule01", ChainJsonFile1, Options.WithConfig(config));
var msg1 = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
var run1 = ruleEngine.OnMsgAndWaitAsync(msg1, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("msg1处理结果=====");
    Console.WriteLine($"{Show(msg)} {err?.Message}");
}));

var ruleEngine2 = Rules.New("rule02", ChainJsonFile2, Options.WithConfig(config));
var msg2 = RuleMsg.New("TEST_MSG_TYPE2", DataTypes.Json, metaData, """{"temperature":30}""");
var run2 = ruleEngine2.OnMsgAndWaitAsync(msg2, Options.OnEnd((ctx, msg, err, _) =>
{
    Console.WriteLine("msg2处理结果=====");
    Console.WriteLine($"{Show(msg)} {err?.Message}");
}));

await Task.WhenAll(run1, run2);

partial class Program
{
    static string Show(RuleMsg m) => $"{{id={m.Id} type={m.Type} dataType={m.DataType} data={m.GetData()} metadata={GoJson.Serialize(m.Metadata.Values())}}}";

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
            "id": "rule02",
            "name": "测试规则链",
            "root": true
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
