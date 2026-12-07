#:project ../../../src/RuleGo/RuleGo.csproj
// A rule chain whose DSL embeds an MQTT endpoint: three topic routers feed JSON and binary processors.
// Port of examples/mqtt_endpoint_example/server/server.go. Needs a broker on 127.0.0.1:1883. Stop with Ctrl+C.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RuleGo;
using RuleGo.Types;
using RuleGo.Utils;

var chainDsl = await File.ReadAllTextAsync(File.Exists("chain_dsl.json") ? "chain_dsl.json" : Path.Combine(SourceDir(), "chain_dsl.json"));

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

var ruleEngine = Rules.New("mqtt_data_processor", chainDsl, Options.WithConfig(config));

Console.WriteLine("MQTT endpoint server started with embedded DSL configuration");
Console.WriteLine("调试模式已启用，将显示详细的节点处理信息");
Console.WriteLine("Subscribed to topics:");
Console.WriteLine("  - sensors/+/data (JSON data)");
Console.WriteLine("  - devices/+/command (Binary data)");
Console.WriteLine("  - system/# (All system messages)");
Console.WriteLine("Press Ctrl+C to stop the server");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;

Console.WriteLine("\nShutting down server...");
await ruleEngine.StopAsync();
Console.WriteLine("Server stopped");

static string SourceDir([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
