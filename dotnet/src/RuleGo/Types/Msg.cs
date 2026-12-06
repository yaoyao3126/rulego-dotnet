using System.Collections.Frozen;
namespace RuleGo.Types;

/// <summary>Copy-on-write string map carried by every message. Thread safe.</summary>
public sealed class Metadata
{
    private readonly Lock _lock = new();
    private Dictionary<string, string> _data;
    private bool _shared;

    public Metadata() => _data = [];
    private Metadata(Dictionary<string, string> data, bool shared) => (_data, _shared) = (data, shared);

    public static Metadata From(IEnumerable<KeyValuePair<string, string>>? data) =>
        data is null ? new() : new(new Dictionary<string, string>(data), false);

    public static Metadata From(Metadata? md) => md is null ? new() : From(md.Values());

    public Metadata Copy()
    {
        lock (_lock) { _shared = true; return new(_data, true); }
    }

    private void EnsureUnique()
    {
        if (!_shared) return;
        _data = new(_data);
        _shared = false;
    }

    public bool Has(string key) { lock (_lock) return _data.ContainsKey(key); }
    public string GetValue(string key) { lock (_lock) return _data.GetValueOrDefault(key, ""); }

    public void PutValue(string key, string value)
    {
        if (key.Length == 0) return;
        lock (_lock) { EnsureUnique(); _data[key] = value; }
    }

    public void Delete(string key) { lock (_lock) { EnsureUnique(); _data.Remove(key); } }

    /// <summary>A snapshot the caller owns.</summary>
    public Dictionary<string, string> Values() { lock (_lock) return new(_data); }

    /// <summary>Zero-copy view. Marks the map shared, so later writes copy instead of mutating the view.</summary>
    public IReadOnlyDictionary<string, string> ReadOnlyValues()
    {
        lock (_lock) { _shared = true; return _data; }
    }

    public void ForEach(Func<string, string, bool> fn)
    {
        foreach (var (k, v) in ReadOnlyValues()) if (!fn(k, v)) break;
    }

    public void ReplaceAll(IEnumerable<KeyValuePair<string, string>> data) { lock (_lock) { _data = new(data); _shared = false; } }
    public void Clear() { lock (_lock) { _data = []; _shared = false; } }
    public int Count { get { lock (_lock) return _data.Count; } }
    public string this[string key] { get => GetValue(key); set => PutValue(key, value); }
}

/// <summary>Copy-on-write payload holding text and/or bytes, with a cached JSON parse.</summary>
public sealed class SharedData
{
    private sealed class RefCount { public long Value = 1; }

    private readonly Lock _lock = new();
    private byte[]? _bytes;
    private string? _text;
    private RefCount _refs = new();
    private object? _parsed;
    private long _version;

    public string DataType { get; private set; }
    public Action? OnDataChanged { get; set; }

    private SharedData(string? text, byte[]? bytes, string dataType) => (_text, _bytes, DataType) = (text, bytes, dataType);

    public static SharedData FromText(string data, string dataType = DataTypes.Text) => new(data, null, dataType);
    public static SharedData FromBytes(byte[] data, string dataType = DataTypes.Binary) => new(null, data, dataType);

    public SharedData Copy()
    {
        lock (_lock)
        {
            Interlocked.Increment(ref _refs.Value);
            return new(_text, _bytes, DataType) { _refs = _refs, _parsed = _parsed, _version = _version };
        }
    }

    private void Detach()
    {
        if (Interlocked.Read(ref _refs.Value) <= 1) return;
        Interlocked.Decrement(ref _refs.Value);
        _refs = new();
        _parsed = null;
    }

    private string TextLocked => _text ??= _bytes is null ? "" : Encoding.UTF8.GetString(_bytes);
    private byte[] BytesLocked => _bytes ??= _text is null ? [] : Encoding.UTF8.GetBytes(_text);

    public string Get() { lock (_lock) return TextLocked; }
    /// <summary>Read-only bytes; callers must not modify them.</summary>
    public byte[] GetBytes() { lock (_lock) return BytesLocked; }
    /// <summary>A private copy of the bytes.</summary>
    public byte[] GetMutableBytes() { lock (_lock) { Detach(); return [.. BytesLocked]; } }
    public override string ToString() => Get();
    public void Set(string data) => Replace(data, null);
    public void SetBytes(byte[] data) => Replace(null, data);

    private void Replace(string? text, byte[]? bytes)
    {
        Action? changed;
        lock (_lock)
        {
            Detach();
            (_text, _bytes, _parsed) = (text, bytes, null);
            _version++;
            changed = OnDataChanged;
        }
        changed?.Invoke();
    }

    public int Length { get { lock (_lock) return BytesLocked.Length; } }
    public bool IsEmpty => Length == 0;
    public long GetRefCount() { lock (_lock) return Interlocked.Read(ref _refs.Value); }

    /// <summary>Parses the payload as JSON, caching the result. Throws when the payload is not JSON.</summary>
    public object? GetJsonData()
    {
        string text; long version;
        lock (_lock)
        {
            if (_parsed is not null) return _parsed;
            text = TextLocked;
            version = _version;
        }
        if (text.Length == 0) return new Dict();
        var result = GoJson.Parse(text);
        lock (_lock)
        {
            if (_version == version) return _parsed ??= result;
            return result;
        }
    }

    internal string ToJsonString()
    {
        lock (_lock)
        {
            if (DataType == DataTypes.Binary || (_bytes is not null && !System.Text.Unicode.Utf8.IsValid(_bytes)))
                return Convert.ToHexStringLower(BytesLocked);
            return TextLocked;
        }
    }

    internal static SharedData FromJsonString(string s)
    {
        if (s.Length >= 8 && s.Length % 2 == 0 && s.All(char.IsAsciiHexDigit))
            return FromBytes(Convert.FromHexString(s), DataTypes.Binary);
        return FromText(s, s.Length > 0 && IsLikelyJson(s) ? DataTypes.Json : DataTypes.Text);
    }

    internal static bool IsLikelyJson(string data)
    {
        var s = data.AsSpan().Trim(" \t\r\n");
        if (s.Length < 2) return false;
        var sample = s[..Math.Min(s.Length, 50)];
        return (s[0], s[^1]) switch
        {
            ('{', '}') => sample.Contains('"') && sample.Contains(':'),
            ('[', ']') => sample.Contains('"') || sample.Contains(','),
            _ => false,
        };
    }
}

/// <summary>A message flowing through a rule chain. Copies share payload and metadata until written.</summary>
public sealed class RuleMsg
{
    private sealed class HopState { public long Count; }
    private HopState? _hops;

    public long Ts { get; set; }
    public string Id { get; set; } = "";
    public string DataType { get; set; } = "";
    public string Type { get; set; } = "";
    public SharedData? Data { get; set; }
    public Metadata Metadata { get => field ??= new(); set; } = null!;

    public static RuleMsg New(long ts, string msgType, string dataType, Metadata? metadata, string data) =>
        Create(ts, msgType, dataType, metadata, SharedData.FromText(data, dataType));

    public static RuleMsg New(string msgType, string dataType, Metadata? metadata, string data) => New(0, msgType, dataType, metadata, data);

    public static RuleMsg FromBytes(long ts, string msgType, string dataType, Metadata? metadata, byte[] data) =>
        Create(ts, msgType, dataType, metadata, SharedData.FromBytes(data, dataType));

    public static RuleMsg FromJson(string data) => New(0, "", DataTypes.Json, null, data);
    public static RuleMsg FromJson(byte[] data) => FromBytes(0, "", DataTypes.Json, null, data);

    private static RuleMsg Create(long ts, string msgType, string dataType, Metadata? metadata, SharedData data) => new()
    {
        Ts = ts > 0 ? ts : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Id = Guid.NewGuid().ToString(),
        Type = msgType,
        DataType = dataType,
        Data = data,
        Metadata = metadata ?? new(),
    };

    public string GetData() => Data?.Get() ?? "";
    public byte[] GetBytes() => Data?.GetBytes() ?? [];
    public void SetData(string data) { if (Data is null) Data = SharedData.FromText(data, DataType); else Data.Set(data); }
    public void SetBytes(byte[] data) { if (Data is null) Data = SharedData.FromBytes(data, DataType); else Data.SetBytes(data); }
    public SharedData GetSharedData() => Data ??= SharedData.FromText("", DataType);
    public object? GetJsonData() => Data is null ? new Dict() : Data.GetJsonData();

    public RuleMsg Copy() => new()
    {
        Ts = Ts, Id = Id, Type = Type, DataType = DataType,
        Data = Data?.Copy() ?? SharedData.FromText("", DataType),
        Metadata = Metadata.Copy(),
        _hops = _hops,
    };

    /// <summary>Counts one node hop against the budget shared by every copy of this message.</summary>
    public (bool Exceeded, bool First) BumpHops(long limit)
    {
        var state = _hops ?? Interlocked.CompareExchange(ref _hops, new HopState(), null) ?? _hops;
        var n = Interlocked.Increment(ref state.Count);
        return (n > limit, n == limit + 1);
    }

    public long Hops => _hops is { } h ? Interlocked.Read(ref h.Count) : 0;
}

public sealed record WrapperMsg(RuleMsg Msg, string Err, string NodeId);
