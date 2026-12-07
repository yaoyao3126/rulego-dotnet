#:project ../../src/RuleGo/RuleGo.csproj
// One router shared by two endpoints: messages from MQTT topic /api/v1/msg and from POST http://localhost:9090/api/v1/msg
// both go to a log component. Port of examples/router/router.go. Needs an MQTT broker on 127.0.0.1:1883. Stop with Ctrl+C.
using System.Runtime.InteropServices;
using RuleGo;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Mqtt;
using RuleGo.Endpoints.Rest;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig(c => c.Pool = new WorkerPool());

var router = new Router().From("/api/v1/msg")
    .Transform((router, exchange) => true)
    .Process((router, exchange) => true)
    .To("component:log", new Configuration
    {
        ["jsScript"] = """
            return 'log::Incoming message:\n' + JSON.stringify(msg) + '\nIncoming metadata:\n' + JSON.stringify(metadata)+'\n msgType='+msgType;
            """,
    }).End();

var mqttEndpoint = EndpointRegistry.Default.New(MqttEndpoint.TypeName, config, new Configuration { ["server"] = "127.0.0.1:1883" });
mqttEndpoint.AddInterceptors((router, exchange) => true);
mqttEndpoint.AddRouter(router);
await mqttEndpoint.StartAsync();

var restEndpoint = EndpointRegistry.Default.New(RestEndpoint.TypeName, config, new Configuration { ["server"] = ":9090" });
restEndpoint.AddInterceptors((router, exchange) => exchange.In.GetHeader("userId") != "blacklist");
restEndpoint.AddRouter(router, "POST");
await restEndpoint.StartAsync();
Console.WriteLine("subscribed to /api/v1/msg on 127.0.0.1:1883 and listening on :9090, press Ctrl+C to stop");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;
restEndpoint.Destroy();
mqttEndpoint.Destroy();
