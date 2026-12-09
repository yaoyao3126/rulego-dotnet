#:project ../../src/RuleGo/RuleGo.csproj
// Global properties and user-defined functions (C# delegates and JS scripts) used from node scripts and DSL variables.
// Port of examples/node_config/node_config.go. The restApiCall node posts to ${postUrl}; run a service there to see Success.
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig();
config.Properties["transformJs"] = """
    var value=global.globalValue;
    msg['addField2']=value;
    msg['addValue']=add(1,5);
    msg['isNumber']=isNumber(5);
    msg['entity']=getEntity(5);
    msg['today']=utilsFunc.dateFormat(new Date(), "yyyyMMddhh");
    msgType=handleMsg(msg,metadata,msgType);
    return {'msg':msg,'metadata':metadata,'msgType':msgType};
    """;
config.Properties["globalValue"] = "addValueFromConfig";

// C# functions are called from JS like any other function.
config.RegisterUdf("add", (Func<int, int, int>)((a, b) => a + b));
config.RegisterUdf("getEntity", (Func<string, MyEntity>)(id => new MyEntity(id, "entity name")));
// A plain string, or a Script, registers JS source.
config.RegisterUdf("isNumberScript", """
    function isNumber(value){
        return typeof value === "number";
    }
    """);
config.RegisterUdf("err", """
    function err(value){
        return a;
    }
    """);
config.RegisterUdf("utilsFunScript", new Script(ScriptTypes.Js, """
    var utilsFunc={
        dateFormat:function(date,fmt){
           var o = {
             "M+": date.getMonth() + 1,
             /*月份*/ "d+": date.getDate(),
             /*日*/ "h+": date.getHours(),
             /*小时*/ "m+": date.getMinutes(),
             /*分*/ "s+": date.getSeconds(),
             /*秒*/ "q+": Math.floor((date.getMonth() + 3) / 3),
             /*季度*/ S: date.getMilliseconds() /*毫秒*/,
           };
           fmt = fmt.replace(/(y+)/, function(match, group) {
             return (date.getFullYear() + "").substr(4 - group.length);
           });
           for (var k in o) {
             fmt = fmt.replace(new RegExp("(" + k + ")"), function(match, group) {
               return group.length == 1 ? o[k] : ("00" + o[k]).substr(("" + o[k]).length);
             });
           }
           return fmt;
        },
        isArray:function(arg){
          if (typeof Array.isArray === 'undefined') {
            return Object.prototype.toString.call(arg) === '[object Array]'
            }
            return Array.isArray(arg)
        },
        isObject: function(value){
            if (!data || this.isArray(data)) {
              return false;
            }
            return data instanceof Object;
        },
        isNumber: function(value){
            return typeof value === "number";
        },
    }
    """));
config.RegisterUdf("handleMsg", (Func<Dictionary<string, object?>, Dictionary<string, object?>, string, string>)((msg, metadata, msgType) =>
{
    msg["returnFromGo"] = "returnFromGo";
    msg["hasAaRuleChain"] = Rules.Get("aa") is not null;
    return "returnFromGoMsgType";
}));

var metaData = new Metadata { ["postUrl"] = "http://127.0.0.1:8080/api/msg" };
var ruleEngine = Rules.New("rule01", ChainJsonFile, Options.WithConfig(config));

var msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":41}""");
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
    Console.WriteLine($"第一次执行 {Show(msg)} {err?.Message}")));

metaData = new Metadata { ["postUrl"] = "http://127.0.0.1:8080/api/msg2" };
msg = RuleMsg.New("TEST_MSG_TYPE1", DataTypes.Json, metaData, """{"temperature":42}""");
await ruleEngine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, msg, err, _) =>
    Console.WriteLine($"第二次执行 {Show(msg)} {err?.Message}")));

sealed record MyEntity(string Id, string Name);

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
                  "jsScript": "${global.transformJs}"
                }
              },
              {
                "id": "s2",
                "type": "restApiCall",
                "name": "调用restApi增强数据",
                "configuration": {
                  "restEndpointUrlPattern": "${postUrl}",
                  "requestMethod": "POST",
                  "maxParallelRequestsCount": 200
                }
              },
              {
                "id": "s4",
                "type": "log",
                "name": "记录响应日志",
                "configuration": {
                  "jsScript": "return '响应\\n Incoming message:\\n' + JSON.stringify(msg) + '\\nIncoming metadata:\\n' + JSON.stringify(metadata);"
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
                "toId": "s4",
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
