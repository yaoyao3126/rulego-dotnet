#:project ../../src/RuleGo/RuleGo.csproj
// Serves the component form definitions (what a visual editor needs) on GET http://localhost:9090/api/v1/components.
// Port of examples/ui_api/ui_api.go. Stop with Ctrl+C.
using System.Runtime.InteropServices;
using System.Text;
using RuleGo;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
using RuleGo.Types;
using RuleGo.Utils;

var config = Rules.NewConfig(c => c.Pool = new WorkerPool());
var restEndpoint = (IHttpEndpoint)EndpointRegistry.Default.New(RestEndpoint.TypeName, config, new Configuration { ["server"] = ":9090" });
restEndpoint.AddInterceptors((router, exchange) =>
{
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetHeader("Access-Control-Allow-Origin", "*");
    return exchange.In.GetHeader("userId") != "blacklist";
});

var router1 = new Router().From("/api/v1/components").Process((router, exchange) =>
{
    try
    {
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(GoJson.Serialize(Rules.Registry.GetComponentForms().Values)));
    }
    catch (Exception e)
    {
        exchange.Out.SetStatusCode(400);
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(e.Message));
    }
    return true;
}).End();

restEndpoint.Map("GET", router1);
await restEndpoint.StartAsync();
Console.WriteLine("listening on :9090, press Ctrl+C to stop");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;
restEndpoint.Destroy();
