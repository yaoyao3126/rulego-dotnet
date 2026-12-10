using System.Buffers.Binary;
namespace RuleGo.Endpoints.Net;

/// <summary>Cuts a byte stream into packets. Returns null at end of stream.</summary>
public abstract class PacketSplitter
{
    public const string Line = "line", Fixed = "fixed", Delimiter = "delimiter";
    public abstract Task<byte[]?> ReadPacketAsync(BufferedStream stream, CancellationToken ct);

    private delegate PacketSplitter Factory(string mode, int packetSize, string delimiter, int maxPacketSize);

    private static readonly Dictionary<string, Factory> Modes = new(StringComparer.Ordinal)
    {
        [Line] = (_, _, _, max) => new DelimiterSplitter([(byte)'\n'], max, trimLine: true),
        [Fixed] = (_, size, _, _) => size > 0 ? new FixedSplitter(size) : throw new RuleGoException("packetSize must be greater than 0 for fixed mode"),
        [Delimiter] = (_, _, d, max) => d.Length > 0 ? new DelimiterSplitter(ParseDelimiter(d), max, trimLine: false) : throw new RuleGoException("delimiter must be specified for delimiter mode"),
        ["length_prefix_le"] = LengthPrefix, ["length_prefix_be"] = LengthPrefix, ["length_prefix_le_inc"] = LengthPrefix, ["length_prefix_be_inc"] = LengthPrefix,
    };

    public static PacketSplitter Create(string mode, int packetSize, string delimiter, int maxPacketSize)
    {
        mode = mode.Length == 0 ? Line : mode.ToLowerInvariant();
        return Modes.TryGetValue(mode, out var create) ? create(mode, packetSize, delimiter, maxPacketSize) : throw new RuleGoException($"unsupported packet mode: {mode}");
    }

    /// <summary>A 1-4 byte length header, little or big endian, counting itself when the mode ends in _inc.</summary>
    private static LengthPrefixSplitter LengthPrefix(string mode, int packetSize, string _, int maxPacketSize)
    {
        if (packetSize is < 1 or > 4) throw new RuleGoException("packetSize must be between 1 and 4 for length_prefix mode");
        return new LengthPrefixSplitter(packetSize, mode.Contains("_be", StringComparison.Ordinal), mode.EndsWith("_inc", StringComparison.Ordinal), maxPacketSize);
    }

    /// <summary>Every packet until the stream ends; each read is cancelled after <paramref name="readTimeout"/> seconds (plus 5s grace) when positive.</summary>
    public async Task ReadAllAsync(System.Net.Sockets.Socket socket, int readTimeout, Func<byte[], Task> onPacket, CancellationToken ct)
    {
        await using var stream = new BufferedStream(new System.Net.Sockets.NetworkStream(socket));
        while (true)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (readTimeout > 0) read.CancelAfter(TimeSpan.FromSeconds(readTimeout + 5));
            if (await ReadPacketAsync(stream, read.Token).ConfigureAwait(false) is not { } packet) return;
            await onPacket(packet).ConfigureAwait(false);
        }
    }

    private static byte[] ParseDelimiter(string d)
    {
        if (!d.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Encoding.UTF8.GetBytes(d);
        if (d.Length % 2 != 0 || d.Length == 2) throw new RuleGoException("invalid hex delimiter format");
        try { return Convert.FromHexString(d.AsSpan(2)); } catch (FormatException e) { throw new RuleGoException("invalid hex delimiter: " + e.Message, e); }
    }

    private protected static async Task<int> ReadByteAsync(BufferedStream s, byte[] one, CancellationToken ct) => await s.ReadAsync(one, ct).ConfigureAwait(false) == 0 ? -1 : one[0];

    private sealed class FixedSplitter(int size) : PacketSplitter
    {
        public override async Task<byte[]?> ReadPacketAsync(BufferedStream s, CancellationToken ct)
        {
            var b = new byte[size];
            return await s.ReadAtLeastAsync(b, size, false, ct).ConfigureAwait(false) == size ? b : null;
        }
    }

    private sealed class DelimiterSplitter(byte[] delimiter, int max, bool trimLine) : PacketSplitter
    {
        public override async Task<byte[]?> ReadPacketAsync(BufferedStream s, CancellationToken ct)
        {
            var packet = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var b = await ReadByteAsync(s, one, ct).ConfigureAwait(false);
                if (b < 0) return null;
                packet.Add((byte)b);
                // Go leaves line and delimiter packets unbounded, letting a peer exhaust memory.
                if (max > 0 && packet.Count > max) throw new RuleGoException($"packet too large: {packet.Count} > {max}");
                if (packet.Count < delimiter.Length || !EndsWith(packet)) continue;
                if (trimLine) TrimLineEnd(packet);
                return [.. packet];
            }
        }

        /// <summary>Drops the "\n" and a "\r" before it.</summary>
        private static void TrimLineEnd(List<byte> packet)
        {
            packet.RemoveAt(packet.Count - 1);
            if (packet.Count > 0 && packet[^1] == '\r') packet.RemoveAt(packet.Count - 1);
        }

        private bool EndsWith(List<byte> p)
        {
            for (var i = 1; i <= delimiter.Length; i++) if (p[^i] != delimiter[^i]) return false;
            return true;
        }
    }

    private sealed class LengthPrefixSplitter(int prefixSize, bool bigEndian, bool includesPrefix, int max) : PacketSplitter
    {
        public override async Task<byte[]?> ReadPacketAsync(BufferedStream s, CancellationToken ct)
        {
            var prefix = new byte[prefixSize];
            if (await s.ReadAtLeastAsync(prefix, prefixSize, false, ct).ConfigureAwait(false) < prefixSize) return null;
            var wide = new byte[4];
            prefix.CopyTo(wide, bigEndian ? 4 - prefixSize : 0);
            var length = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(wide) : BinaryPrimitives.ReadUInt32LittleEndian(wide);
            if (length > max) throw new RuleGoException($"packet too large: {length} > {max}");
            if (includesPrefix && length < prefixSize) throw new RuleGoException($"invalid packet length: {length} < prefix size {prefixSize}");
            var data = new byte[includesPrefix ? length : length + prefixSize];
            prefix.CopyTo(data, 0);
            var rest = data.Length - prefixSize;
            return await s.ReadAtLeastAsync(data.AsMemory(prefixSize), rest, false, ct).ConfigureAwait(false) == rest ? data : null;
        }
    }
}
