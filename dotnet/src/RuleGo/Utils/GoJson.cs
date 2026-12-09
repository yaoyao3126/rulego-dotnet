using System.Text.Json;
namespace RuleGo.Utils;

/// <summary>
/// JSON with Go's encoding/json conventions, so DSL and messages stay byte-compatible with the Go engine:
/// declaration-ordered fields, sorted map keys, omitempty, case-insensitive decoding, no HTML escaping.
/// Reading is here; writing is <see cref="GoJsonWriter"/>, binding onto CLR types <see cref="GoJsonBinder"/>.
/// </summary>
public static class GoJson
{
    public static object? Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    /// <summary>Parses into Dictionary / List / double / string / bool / null.</summary>
    public static object? Parse(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        try
        {
            if (!reader.Read()) throw new RuleGoException("unexpected end of JSON input");
            var v = ReadValue(ref reader);
            if (reader.Read()) throw new RuleGoException("invalid character after top-level value");
            return v;
        }
        catch (JsonException e)
        {
            throw new RuleGoException(utf8.Trim((byte)' ').IsEmpty ? "unexpected end of JSON input" : "invalid JSON: " + e.Message, e);
        }
    }

    public static bool TryParse(string json, out object? value)
    {
        try { value = Parse(json); return true; }
        catch (RuleGoException) { value = null; return false; }
    }

    public static T Deserialize<T>(string json) => (T)GoJsonBinder.Bind(Parse(json), typeof(T))!;
    public static T Deserialize<T>(byte[] json) => (T)GoJsonBinder.Bind(Parse(json), typeof(T))!;

    public static string Serialize(object? value, bool indent = false) => GoJsonWriter.Write(value, indent);

    public static byte[] SerializeToUtf8(object? value) => Encoding.UTF8.GetBytes(Serialize(value));

    /// <summary>The type arguments of <paramref name="def"/> as <paramref name="t"/> implements it, or null.</summary>
    internal static Type[]? GetGeneric(Type t, Type def) =>
        (t.IsGenericType && t.GetGenericTypeDefinition() == def ? t : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == def))?.GetGenericArguments();

    private static object? ReadValue(ref Utf8JsonReader r) => r.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        JsonTokenType.Number => r.GetDouble(),
        JsonTokenType.String => ReadString(ref r),
        JsonTokenType.StartArray => ReadArray(ref r),
        JsonTokenType.StartObject => ReadObject(ref r),
        _ => throw new JsonException($"unexpected token {r.TokenType}"),
    };

    private static List<object?> ReadArray(ref Utf8JsonReader r)
    {
        var list = new List<object?>();
        while (r.Read() && r.TokenType != JsonTokenType.EndArray) list.Add(ReadValue(ref r));
        return list;
    }

    private static Dict ReadObject(ref Utf8JsonReader r)
    {
        var map = new Dict();
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            var key = ReadString(ref r);
            r.Read();
            map[key] = ReadValue(ref r);
        }
        return map;
    }

    /// <summary>Like Go, invalid UTF-8 and lone surrogates become U+FFFD instead of failing.</summary>
    private static string ReadString(ref Utf8JsonReader r)
    {
        if (!r.ValueIsEscaped) return Encoding.UTF8.GetString(r.ValueSpan);
        try { return r.GetString()!; }
        catch (InvalidOperationException) { return ReplaceLoneSurrogates(Unescape(Encoding.UTF8.GetString(r.ValueSpan))); }
    }

    private static readonly Dictionary<char, char> Escapes = new() { ['n'] = '\n', ['t'] = '\t', ['r'] = '\r', ['b'] = '\b', ['f'] = '\f' };

    /// <summary>Escapes of text the reader already validated, so every \u has four hex digits.</summary>
    private static StringBuilder Unescape(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { sb.Append(raw[i]); continue; }
            var c = raw[++i];
            if (c != 'u') { sb.Append(Escapes.GetValueOrDefault(c, c)); continue; }
            sb.Append((char)int.Parse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            i += 4;
        }
        return sb;
    }

    private static string ReplaceLoneSurrogates(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++)
        {
            if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) i++;
            else if (char.IsSurrogate(sb[i])) sb[i] = '\uFFFD';
        }
        return sb.ToString();
    }
}
