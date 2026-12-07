#:project ../../src/RuleGo/RuleGo.csproj
// Transforms a message, enriches it through a REST call, and logs the failure branch.
// Port of examples/call_rest_service/call_rest_service.go. Point restEndpointUrlPattern at a service you run.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
var metaData = new Metadata { ["productType"] = "test01" };

var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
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
                  "jsScript": "metadata['name']='test02';\n metadata['index']=22;\n msg['addField']='addValue2'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              },
              {
                "id": "s2",
                "type": "restApiCall",
                "name": "调用restApi增强数据",
                "configuration": {
                  "restEndpointUrlPattern": "http://192.168.136.26:9099/api/msgHandle",
                  "requestMethod": "POST",
                  "maxParallelRequestsCount": 200
                }
              },
              {
                "id": "s3",
                "type": "jsTransform",
                "name": "继续转换http响应数据",
                "configuration": {
                  "jsScript": "msg['addField2']='addValue22'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              },
              {
                "id": "s4",
                "type": "log",
                "name": "请求错误记录日志",
                "configuration": {
                  "jsScript": "return '请求出错\\n Incoming message:\\n' + JSON.stringify(msg) + '\\nIncoming metadata:\\n' + JSON.stringify(metadata);"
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
                "type": "Success"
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
