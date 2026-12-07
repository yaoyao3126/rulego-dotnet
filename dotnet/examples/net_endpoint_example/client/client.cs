// Sends three binary device commands, each terminated by '\n', to the NET endpoint server and decodes the replies.
// Port of examples/net_endpoint_example/client/client.go. Uses only the .NET base library. Start the server first.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;

const string Host = "localhost";
const int Port = 8088;

Console.WriteLine("NET Client Example");
Console.WriteLine($"Connecting to server at {Host}:{Port}");
using var tcp = new TcpClient();
await tcp.ConnectAsync(Host, Port);
await using var stream = tcp.GetStream();
Console.WriteLine("Connected to server successfully");

Console.WriteLine("\n=== Sending Binary Data ===");
(ushort DeviceId, byte Command, uint Value)[] commands = [(1001, 0x01, 100), (1002, 0x02, 255), (1003, 0x03, 0)];
foreach (var (i, cmd) in commands.Index())
{
    // deviceId(2) + command(1) + value(4), big-endian, then the 0x0A delimiter
    var packet = new byte[8];
    BinaryPrimitives.WriteUInt16BigEndian(packet, cmd.DeviceId);
    packet[2] = cmd.Command;
    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(3), cmd.Value);
    packet[7] = (byte)'\n';
    Console.WriteLine($"Sending binary data {i + 1}: Device={cmd.DeviceId}, Command=0x{cmd.Command:X2}, Value={cmd.Value} (hex: {Convert.ToHexString(packet, 0, 7)})");

    var started = Stopwatch.StartNew();
    await stream.WriteAsync(packet);
    try
    {
        await ReadAndDisplayResponse(started);
    }
    catch (Exception e)
    {
        Console.WriteLine($"Failed to read response: {e.Message}");
        continue;
    }
    await Task.Delay(TimeSpan.FromSeconds(1));
}
Console.WriteLine("Client finished sending data");

async Task ReadAndDisplayResponse(Stopwatch started)
{
    var response = new List<byte>();
    var one = new byte[1];
    do
    {
        if (await stream.ReadAsync(one) == 0) throw new EndOfStreamException("connection closed");
        response.Add(one[0]);
    } while (one[0] != '\n');

    Console.WriteLine($"Response Time: {started.Elapsed}");
    Console.WriteLine("=== Binary Response ===");
    Console.WriteLine($"Length: {response.Count} bytes");
    Console.WriteLine($"Hex: {string.Join(' ', response.Select(b => b.ToString("X2")))}");
    Console.WriteLine($"ASCII: {string.Concat(response.Select(b => b is >= 32 and <= 126 ? ((char)b).ToString() : b == '\n' ? "\\n" : "."))}");

    var data = response[..^1];
    if (data.Count >= 4)
    {
        var deviceId = (ushort)(data[1] << 8 | data[2]);
        Console.WriteLine("Decoded:");
        Console.WriteLine($"  Status: 0x{data[0]:X2} ({(data[0] == 0x01 ? "Success" : "Error")})");
        Console.WriteLine($"  Device ID: {deviceId} (0x{deviceId:X4})");
        Console.WriteLine($"  Command Echo: 0x{data[3]:X2}");
    }
    else if (data.Count >= 2)
    {
        Console.WriteLine("Decoded Error:");
        Console.WriteLine($"  Status: 0x{data[0]:X2} (Error)");
        Console.WriteLine($"  Error Code: 0x{data[1]:X2}");
    }
    Console.WriteLine("========================");
}
