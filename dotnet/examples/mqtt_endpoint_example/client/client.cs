#:project ../../../src/RuleGo/RuleGo.csproj
// Publishes JSON sensor readings, binary device commands and system messages for the MQTT endpoint server.
// Port of examples/mqtt_endpoint_example/client/client.go. Start the server first.
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RuleGo.Utils;

const string MqttServer = "127.0.0.1:1883";
const string ClientId = "rulego_mqtt_client_example";

Console.WriteLine("MQTT Client Example");
Console.WriteLine($"Connecting to MQTT broker at {MqttServer}");

using var client = await MqttClientWrapper.ConnectAsync(
    new MqttConfiguration { Server = MqttServer, Qos = 1, ClientId = ClientId }, TimeSpan.FromSeconds(10));
Console.WriteLine("Connected to MQTT broker successfully");

await SendJsonData();
await SendBinaryData();
await SendSystemMessages();
Console.WriteLine("Client finished sending data");

async Task SendJsonData()
{
    Console.WriteLine("\n=== Sending JSON Sensor Data ===");
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    SensorData[] sensorData =
    [
        new("TEMP_001", 23.5, 65.2, now, "Office Room A", 85.6),
        new("TEMP_002", 35.8, 58.7, now, "Warehouse B", 92.3),   // high temperature
        new("HUM_001", 22.1, 75.5, now, "Laboratory C", 78.9),   // high humidity
    ];
    foreach (var (i, data) in sensorData.Index())
    {
        var jsonData = JsonSerializer.SerializeToUtf8Bytes(data, ClientJson.Default.SensorData);
        var topic = $"sensors/{data.SensorId}/data";
        Console.WriteLine($"Publishing JSON data {i + 1} to topic '{topic}': {Encoding.UTF8.GetString(jsonData)}");
        await Publish(topic, jsonData);
    }
}

async Task SendBinaryData()
{
    Console.WriteLine("\n=== Sending Binary Device Commands ===");
    DeviceCommand[] commands =
    [
        new(1001, 0x01, 100),   // SET_PARAMETER
        new(1002, 0x02, 255),   // GET_STATUS
        new(1003, 0x03, 0),     // RESET
        new(1004, 0x04, 50),    // SET_THRESHOLD
    ];
    foreach (var (i, cmd) in commands.Index())
    {
        // deviceId(2) + command(1) + value(4), big-endian
        var binaryData = new byte[7];
        BinaryPrimitives.WriteUInt16BigEndian(binaryData, cmd.DeviceId);
        binaryData[2] = cmd.Command;
        BinaryPrimitives.WriteUInt32BigEndian(binaryData.AsSpan(3), cmd.Value);
        var topic = $"devices/{cmd.DeviceId}/command";
        Console.WriteLine($"Publishing binary data {i + 1} to topic '{topic}': Device={cmd.DeviceId}, Command=0x{cmd.Command:X2}, Value={cmd.Value}");
        await Publish(topic, binaryData);
    }
}

async Task SendSystemMessages()
{
    Console.WriteLine("\n=== Sending System Messages ===");
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    SystemMessage[] systemMessages =
    [
        new("SYS_001", "INFO", "DataProcessor", "System startup completed successfully", now),
        new("SYS_002", "WARNING", "TemperatureMonitor", "High temperature detected in zone B", now),
        new("SYS_003", "ERROR", "NetworkManager", "Connection timeout to external service", now),
    ];
    foreach (var (i, msg) in systemMessages.Index())
    {
        var jsonData = JsonSerializer.SerializeToUtf8Bytes(msg, ClientJson.Default.SystemMessage);
        var topic = $"system/{msg.Level}";
        Console.WriteLine($"Publishing system message {i + 1} to topic '{topic}': {Encoding.UTF8.GetString(jsonData)}");
        await Publish(topic, jsonData);
    }
}

async Task Publish(string topic, byte[] payload)
{
    try
    {
        await client.PublishAsync(topic, 1, payload);
    }
    catch (Exception e)
    {
        Console.WriteLine($"Failed to publish: {e.Message}");
        return;
    }
    await Task.Delay(TimeSpan.FromSeconds(1));
}

sealed record SensorData(string SensorId, double Temperature, double Humidity, long Timestamp, string Location, double BatteryLevel);
sealed record SystemMessage(string MessageId, string Level, string Source, string Content, long Timestamp);
sealed record DeviceCommand(ushort DeviceId, byte Command, uint Value);

// Source-generated serializers with camelCase names, matching the Go struct tags.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SensorData))]
[JsonSerializable(typeof(SystemMessage))]
sealed partial class ClientJson : JsonSerializerContext;
