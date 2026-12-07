#:project ../../src/RuleGo/RuleGo.csproj
// An HTTP endpoint on :9090 with an interceptor and seven routers: plain processing, routing to chains (fixed,
// from a header, from the path), waiting for the chain result, and routing straight to a component.
// Port of examples/http_endpoint/http_endpoint.go. Stop with Ctrl+C.
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Http;
using RuleGo;
using RuleGo.Components.Action;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig(c => c.Pool = new WorkerPool());
Rules.New("default", DefaultChain1, Options.WithConfig(config));
Rules.New("default2", DefaultChain2, Options.WithConfig(config));

var restEndpoint = EndpointRegistry.Default.New(RestEndpoint.TypeName, config, new Configuration { ["server"] = ":9090" });
// Requests from the blacklisted user are rejected before any router runs.
restEndpoint.AddInterceptors((router, exchange) => exchange.In.GetHeader("userId") != "blacklist");

var router1 = new Router().From("/api/v1/hello/:name").Process((router, exchange) =>
{
    if (exchange.In is RestRequestMessage request)
    {
        if (request.HttpContext.Request.Method != HttpMethods.Get)
        {
            exchange.Out.SetStatusCode(StatusCodes.Status405MethodNotAllowed);
            return false;
        }
        exchange.Out.SetHeader("Content-Type", "application/json");
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(exchange.In.From() + "\n"));
        exchange.Out.SetBody("s1 process\n"u8.ToArray());
        // Returning false stops the remaining processes.
        return request.GetMsg()!.Metadata.GetValue("name") != "break";
    }
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetBody(Encoding.UTF8.GetBytes(exchange.In.From()));
    exchange.Out.SetBody("s1 process\n"u8.ToArray());
    return true;
}).Process((router, exchange) =>
{
    exchange.Out.SetBody("s2 process\n"u8.ToArray());
    return true;
}).End();

// Routes to the chain with id "default".
var router2 = new Router().From("/api/v1/msg2Chain1/:msgType").To("chain:default").End();

// Picks the chain from the userId header.
var router3 = new Router().From("/api/v1/msg2Chain2/:msgType").Transform(SetTypeAndUser).To("chain:${userId}").End();

// Same, and answers "ok" without waiting for the chain.
var router4 = new Router().From("/api/v1/msg2Chain3/:msgType").Transform(SetTypeAndUser).Process((router, exchange) =>
{
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetBody("ok"u8.ToArray());
    return true;
}).To("chain:${userId}").End();

// Takes the chain id from the path, waits for the chain, and returns its output or error.
var router5 = new Router().From("/api/v1/msg2Chain4/:chainId").To("chain:${chainId}").Wait().Process((router, exchange) =>
{
    if (exchange.Out.Error is { } err)
    {
        exchange.Out.SetStatusCode(400);
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(err.Message));
    }
    else
    {
        exchange.Out.SetHeader("Content-Type", "application/json");
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(exchange.Out.GetMsg()!.GetData()));
    }
    return true;
}).End();

// Sends the message to a component instance created here.
var logNode = new LogNode();
logNode.Init(config, new Configuration
{
    ["jsScript"] = """
        return 'log::Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata);
        """,
});
var router6 = new Router().From("/api/v1/msgToComponent1/:msgType").Transform(SetType).Process((router, exchange) =>
{
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetBody("ok"u8.ToArray());
    return true;
}).ToComponent(logNode).End();

// Sends the message to a component created by type, waits, and returns its output.
var router7 = new Router().From("/api/v1/msgToComponent2/:msgType").Transform(SetType).Process((router, exchange) => true)
    .To("component:log", new Configuration
    {
        ["jsScript"] = """
            return 'log::Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata);
            """,
    })
    .Wait()
    .Process((router, exchange) =>
    {
        exchange.Out.SetHeader("Content-Type", "application/json");
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(exchange.Out.GetMsg()!.GetData()));
        return true;
    }).End();

restEndpoint.AddRouter(router1, "GET");
restEndpoint.AddRouter(router2, "POST");
restEndpoint.AddRouter(router3, "POST");
restEndpoint.AddRouter(router4, "POST");
restEndpoint.AddRouter(router5, "POST");
restEndpoint.AddRouter(router6, "POST");
restEndpoint.AddRouter(router7, "POST");
await restEndpoint.StartAsync();
Console.WriteLine("listening on :9090, press Ctrl+C to stop");

await WaitForExitSignal();
restEndpoint.Destroy();

partial class Program
{
    /// <summary>Uses the :msgType path variable as the message type.</summary>
    static bool SetType(Router router, Exchange exchange)
    {
        var msg = exchange.In.GetMsg()!;
        msg.Type = msg.Metadata.GetValue("msgType");
        return true;
    }

    /// <summary>Also copies the userId header (default "default") into the metadata, for chain:${userId}.</summary>
    static bool SetTypeAndUser(Router router, Exchange exchange)
    {
        SetType(router, exchange);
        var userId = exchange.In.GetHeader("userId");
        exchange.In.GetMsg()!.Metadata["userId"] = userId is "" ? "default" : userId;
        return true;
    }

    static async Task WaitForExitSignal()
    {
        var stop = new TaskCompletionSource();
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
        await stop.Task;
    }

    const string DefaultChain1 = """
        {
          "ruleChain": {
            "name": "测试规则链",
            "id": "default"
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "jsTransform",
                "name": "转换",
                "debugMode": true,
                "configuration": {
                  "jsScript": "msg=msg||{};metadata['name']='defaultTest02';\n metadata['index']=11;\n msg['addField']='defaultAddValue2'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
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

    const string DefaultChain2 = """
        {
          "ruleChain": {
            "name": "测试规则链",
            "id": "default2"
          },
          "metadata": {
            "nodes": [
              {
                "id": "s1",
                "type": "jsTransform",
                "name": "转换",
                "debugMode": true,
                "configuration": {
                  "jsScript": "metadata['name']='default2Test02';\n metadata['index']=22;\n msg['addField']='default2AddValue2'; return {'msg':msg,'metadata':metadata,'msgType':msgType};"
                }
              }
            ],
            "connections": []
          }
        }
        """;
}
