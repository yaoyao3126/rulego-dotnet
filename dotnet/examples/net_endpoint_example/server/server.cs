#:project ../../../src/RuleGo/RuleGo.csproj
// A rule chain whose DSL embeds a TCP endpoint on :8088 that splits packets on 0x0A, parses binary device commands
// in JS, and writes a binary reply. Port of examples/net_endpoint_example/server/server.go. Stop with Ctrl+C.
//
// Pass another DSL to try the other packet modes, e.g.
//   dotnet run server.cs -- ../alternative_solutions/fixed_length_example.json
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var dslPath = args.Length > 0 ? args[0] : File.Exists("chain_dsl.json") ? "chain_dsl.json" : Path.Combine(SourceDir(), "chain_dsl.json");
var chainDsl = await File.ReadAllTextAsync(dslPath);

var config = Rules.NewConfig(c =>
{
    c.Pool = new WorkerPool();
    c.OnDebug = (chainId, flowType, nodeId, msg, relationType, err) =>
    {
        var errStr = err is null ? "" : $", 错误: {err.Message}";
        var metadataStr = msg.Metadata.Count > 0 ? $", 元数据: {GoJson.Serialize(msg.Metadata.Values())}" : "";
        var data = msg.DataType == DataTypes.Binary ? Convert.ToHexStringLower(msg.GetBytes()) : msg.GetData();
        Console.WriteLine($"[节点处理调试] 链: {chainId}, 类型: {flowType}, 节点: {nodeId}, 关系: {relationType}, 消息类型: {msg.Type}, 数据类型: {msg.DataType}, 数据: {data}{errStr}{metadataStr}");
    };
});

// An empty id keeps the chain's own id, which the routers' "to" paths refer to.
var ruleEngine = Rules.New("", chainDsl, Options.WithConfig(config));
var endpoint = ruleEngine.Definition.Metadata.Endpoints?.FirstOrDefault();

Console.WriteLine("NET endpoint server started with embedded DSL configuration");
Console.WriteLine("调试模式已启用，将显示详细的节点处理信息");
Console.WriteLine($"Server listening on {endpoint?.Configuration?.GetValueOrDefault("server")} ({endpoint?.Configuration?.GetValueOrDefault("packetMode")} mode)");
Console.WriteLine("Press Ctrl+C to stop the server");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;

Console.WriteLine("\nShutting down server...");
await ruleEngine.StopAsync();
Console.WriteLine("Server stopped");

static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
