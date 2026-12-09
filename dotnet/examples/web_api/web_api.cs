#:project ../../src/RuleGo/RuleGo.csproj
// A small web API on :9090: a GET handler written in C#, and POST routes into a chain or a component.
// Port of examples/web_api/web_api.go. Stop with Ctrl+C.
using System.Runtime.InteropServices;
using System.Text;
using RuleGo;
using RuleGo.Components.Action;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig(c => c.Pool = new WorkerPool());
Rules.New("default", ChainJsonFile, Options.WithConfig(config));

var restEndpoint = (IHttpEndpoint)EndpointRegistry.Default.New(RestEndpoint.TypeName, config, new Configuration { ["server"] = ":9090" });
restEndpoint.AddInterceptors((router, exchange) => exchange.In.GetHeader("userId") != "blacklist");

var router1 = new Router().From("/api/v1/user/:id").Process((router, exchange) =>
{
    var id = exchange.In.GetMsg()!.Metadata.GetValue("id");
    exchange.Out.SetBody(Encoding.UTF8.GetBytes(GoJson.Serialize(new User(id, "test"))));
    return true;
}).End();
restEndpoint.Map("GET", router1);

var router2 = new Router().From("/api/v1/userEvent").To("chain:default").End();

var router3 = new Router().From("/api/v1/msg2Chain2/:msgType").Transform((router, exchange) =>
{
    var msg = exchange.In.GetMsg()!;
    msg.Type = msg.Metadata.GetValue("msgType");
    var userId = exchange.In.GetHeader("userId");
    msg.Metadata["userId"] = userId is "" ? "default" : userId;
    return true;
}).Process((router, exchange) =>
{
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetBody("ok"u8.ToArray());
    return true;
}).To("chain:${userId}").Process((router, exchange) =>
{
    // Runs when the chain has finished; the HTTP response has already been sent.
    var outMsg = exchange.Out.GetMsg()!;
    Console.WriteLine($"规则链处理后结果： {outMsg.GetData()} {GoJson.Serialize(outMsg.Metadata.Values())}");
    return true;
}).End();

var logNode = new LogNode();
logNode.Init(config, new Configuration
{
    ["jsScript"] = """
        return 'log::Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata);
        """,
});
var router4 = new Router().From("/api/v1/msgToComponent1/:msgType").Transform(SetType).Process(Ok).ToComponent(logNode).End();

var router5 = new Router().From("/api/v1/msgToComponent2/:msgType").Transform(SetType).Process(Ok)
    .To("component:log", new Configuration
    {
        ["jsScript"] = """
            return 'log::Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata);
            """,
    }).End();

restEndpoint.Map("POST", router2, router3, router4, router5);
await restEndpoint.StartAsync();
Console.WriteLine("listening on :9090, press Ctrl+C to stop");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;
restEndpoint.Destroy();

sealed record User(string Id, string Name);

partial class Program
{
    static bool SetType(Router router, Exchange exchange)
    {
        var msg = exchange.In.GetMsg()!;
        msg.Type = msg.Metadata.GetValue("msgType");
        return true;
    }

    static bool Ok(Router router, Exchange exchange)
    {
        exchange.Out.SetHeader("Content-Type", "application/json");
        exchange.Out.SetBody("ok"u8.ToArray());
        return true;
    }

    const string ChainJsonFile = """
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
