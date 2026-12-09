using System.Collections;
using System.Reflection;
using System.Text.Json;
namespace RuleGo.Utils;

/// <summary>
/// JSON with Go's encoding/json conventions, so DSL and messages stay byte-compatible with the Go engine:
/// declaration-ordered fields, sorted map keys, omitempty, case-insensitive decoding, no HTML escaping.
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

    private static object? ReadValue(ref Utf8JsonReader r)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.Null: return null;
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            case JsonTokenType.Number: return r.GetDouble();
            case JsonTokenType.String: return ReadString(ref r);
            case JsonTokenType.StartArray:
                var list = new List<object?>();
                while (r.Read() && r.TokenType != JsonTokenType.EndArray) list.Add(ReadValue(ref r));
                return list;
            case JsonTokenType.StartObject:
                var map = new Dict();
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    var key = ReadString(ref r);
                    r.Read();
                    map[key] = ReadValue(ref r);
                }
                return map;
            default: throw new JsonException($"unexpected token {r.TokenType}");
        }
    }

    /// <summary>Like Go, invalid UTF-8 and lone surrogates become U+FFFD instead of failing.</summary>
    private static string ReadString(ref Utf8JsonReader r)
    {
        if (!r.ValueIsEscaped) return Encoding.UTF8.GetString(r.ValueSpan);
        try { return r.GetString()!; }
        catch (InvalidOperationException) { }
        var raw = Encoding.UTF8.GetString(r.ValueSpan);
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { sb.Append(raw[i]); continue; }
            switch (raw[++i])
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u': sb.Append((char)int.Parse(raw.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                default: sb.Append(raw[i]); break;
            }
        }
        for (var i = 0; i < sb.Length; i++)
        {
            if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) i++;
            else if (char.IsSurrogate(sb[i])) sb[i] = (char)0xFFFD;
        }
        return sb.ToString();
    }

    public static T Deserialize<T>(string json) => (T)Bind(Parse(json), typeof(T), typeof(T).Name)!;
    public static T Deserialize<T>(byte[] json) => (T)Bind(Parse(json), typeof(T), typeof(T).Name)!;

    private static object? Bind(object? value, Type type, string path)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null) return target.IsValueType && target == type ? Activator.CreateInstance(type) : target == typeof(string) ? "" : null;
        if (target == typeof(object)) return value;
        if (target == typeof(string)) return value as string ?? throw Mismatch(value, type, path);
        if (target == typeof(bool)) return value is bool b ? b : throw Mismatch(value, type, path);
        if (target == typeof(Metadata))
        {
            if (value is not Dict md) throw Mismatch(value, type, path);
            return Metadata.From(md.Select(p => KeyValuePair.Create(p.Key, p.Value as string ?? throw Mismatch(p.Value, typeof(string), path))));
        }
        if (target == typeof(SharedData)) return SharedData.FromJsonString(value as string ?? throw Mismatch(value, type, path));
        if (target.IsEnum) return value is double ed ? Enum.ToObject(target, (int)ed) : Enum.Parse(target, (string)value, true);
        if (target.IsPrimitive)
        {
            if (value is not double d) throw Mismatch(value, type, path);
            if (target != typeof(double) && target != typeof(float) && d != Math.Truncate(d)) throw Mismatch(value, type, path);
            try { return Convert.ChangeType(d, target, CultureInfo.InvariantCulture); }
            catch (OverflowException) { throw Mismatch(value, type, path); }
        }
        if (target == typeof(byte[])) return value is string s64 ? Convert.FromBase64String(s64) : throw Mismatch(value, type, path);
        if (target.IsAssignableTo(typeof(IDictionary)))
        {
            if (value is not Dict src) throw Mismatch(value, type, path);
            var vt = GetGeneric(target, typeof(IDictionary<,>))![1];
            var dict = (IDictionary)Activator.CreateInstance(target)!;
            foreach (var (k, v) in src) dict[k] = Bind(v, vt, $"{path}.{k}");
            return dict;
        }
        if (target.IsArray || target.IsAssignableTo(typeof(IList)))
        {
            if (value is not List<object?> src) throw Mismatch(value, type, path);
            var et = target.IsArray ? target.GetElementType()! : GetGeneric(target, typeof(IList<>))![0];
            if (target.IsArray)
            {
                var arr = Array.CreateInstance(et, src.Count);
                for (var i = 0; i < src.Count; i++) arr.SetValue(Bind(src[i], et, path), i);
                return arr;
            }
            var list = (IList)Activator.CreateInstance(target)!;
            foreach (var v in src) list.Add(Bind(v, et, path));
            return list;
        }
        if (value is not Dict obj) throw Mismatch(value, type, path);
        var result = Activator.CreateInstance(target)!;
        foreach (var p in JsonProps.Of(target))
        {
            if (!p.Info.CanWrite) continue;
            if (!obj.TryGetValue(p.Name, out var v))
            {
                var key = obj.Keys.FirstOrDefault(k => k.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
                if (key is null) continue;
                v = obj[key];
            }
            if (v is null) continue;
            p.Info.SetValue(result, Bind(v, p.Info.PropertyType, $"{path}.{p.Name}"));
        }
        return result;
    }

    internal static Type[]? GetGeneric(Type t, Type def) =>
        (t.IsGenericType && t.GetGenericTypeDefinition() == def ? t : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == def))?.GetGenericArguments();

    private static RuleGoException Mismatch(object? value, Type type, string path)
    {
        var kind = value switch { string => "string", double => "number", bool => "bool", Dict => "object", null => "null", _ => "array" };
        return new($"json: cannot unmarshal {kind} into Go struct field {path} of type {GoTypes.Name(type)}");
    }

    public static string Serialize(object? value, bool indent = false)
    {
        var sb = new StringBuilder();
        Write(sb, value, indent ? 0 : -1);
        return sb.ToString();
    }

    public static byte[] SerializeToUtf8(object? value) => Encoding.UTF8.GetBytes(Serialize(value));

    private static void NewLine(StringBuilder sb, int depth) { if (depth >= 0) sb.Append('\n').Append(' ', depth * 2); }

    private static void Write(StringBuilder sb, object? value, int depth)
    {
        var inner = depth < 0 ? -1 : depth + 1;
        switch (value)
        {
            case null: sb.Append("null"); return;
            case string s: WriteString(sb, s); return;
            case bool b: sb.Append(b ? "true" : "false"); return;
            case double d: sb.Append(FormatFloat(d)); return;
            case float f: sb.Append(FormatFloat(f, true)); return;
            case int or long or short or byte or uint or ulong or ushort or sbyte or decimal or System.Numerics.BigInteger:
                sb.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)); return;
            case byte[] bytes: WriteString(sb, Convert.ToBase64String(bytes)); return;
            case Metadata md: Write(sb, md.ReadOnlyValues(), depth); return;
            case SharedData sd: WriteString(sb, sd.ToJsonString()); return;
            case NodeStatus st: WriteString(sb, Enum.IsDefined(st) ? st.ToString().ToLowerInvariant() : "none"); return;
            case Enum e: sb.Append(Convert.ToInt64(e)); return;
            case DateTimeOffset t: WriteString(sb, GoTime.Rfc3339(t)); return;
            case DateTime t: WriteString(sb, GoTime.Rfc3339(new DateTimeOffset(t))); return;
            case Guid g: WriteString(sb, g.ToString()); return;
            case TimeSpan ts: sb.Append(ts.Ticks * 100); return;
            case Delegate: throw new RuleGoException("json: unsupported type: func");
            case JsonElement je: Write(sb, Parse(je.GetRawText()), depth); return;
            case Exception: sb.Append("{}"); return;
        }
        if (value is IEnumerable and not IList && GetGeneric(value.GetType(), typeof(IReadOnlyDictionary<,>)) is not null || value is IDictionary)
        {
            var entries = new List<KeyValuePair<string, object?>>();
            if (value is IDictionary id)
                foreach (DictionaryEntry e in id) entries.Add(new(Str.ToString(e.Key), e.Value));
            else
                foreach (var e in (IEnumerable<KeyValuePair<string, string>>)value) entries.Add(new(e.Key, e.Value));
            if (entries.Count == 0) { sb.Append("{}"); return; }
            entries.Sort(static (a, b) => CompareUtf8(a.Key, b.Key));
            sb.Append('{');
            for (var i = 0; i < entries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                NewLine(sb, inner);
                WriteString(sb, entries[i].Key);
                sb.Append(depth < 0 ? ":" : ": ");
                Write(sb, entries[i].Value, inner);
            }
            NewLine(sb, depth);
            sb.Append('}');
            return;
        }
        if (value is IEnumerable seq)
        {
            sb.Append('[');
            var first = true;
            foreach (var item in seq)
            {
                if (!first) sb.Append(',');
                first = false;
                NewLine(sb, inner);
                Write(sb, item, inner);
            }
            if (!first) NewLine(sb, depth);
            sb.Append(']');
            return;
        }
        sb.Append('{');
        var any = false;
        foreach (var p in JsonProps.Of(value.GetType()))
        {
            var v = p.Info.GetValue(value);
            if (p.OmitEmpty && IsEmpty(v)) continue;
            if (any) sb.Append(',');
            any = true;
            NewLine(sb, inner);
            WriteString(sb, p.Name);
            sb.Append(depth < 0 ? ":" : ": ");
            Write(sb, v, inner);
        }
        if (any) NewLine(sb, depth);
        sb.Append('}');
    }

    private static bool IsEmpty(object? v) => v switch
    {
        null => true, string s => s.Length == 0, bool b => !b, int i => i == 0, long l => l == 0, double d => d == 0,
        ICollection c => c.Count == 0, _ => false,
    };

    internal static int CompareUtf8(string a, string b)
    {
        for (int i = 0, n = Math.Min(a.Length, b.Length); i < n; i++)
        {
            char x = a[i], y = b[i];
            if (x == y) continue;
            // UTF-8 byte order puts surrogate pairs after every BMP character.
            bool sx = char.IsSurrogate(x), sy = char.IsSurrogate(y);
            return sx != sy ? (sx ? 1 : -1) : x - y;
        }
        return a.Length - b.Length;
    }

    internal static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case (char)0x2028 or (char)0x2029: sb.Append("\\u").Append(((int)c).ToString("x4")); break;
                case < ' ': sb.Append("\\u").Append(((int)c).ToString("x4")); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(c).Append(s[++i]); }
                    else sb.Append(char.IsSurrogate(c) ? '�' : c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>encoding/json float formatting: plain notation unless the exponent is below -6 or at least 21.</summary>
    internal static string FormatFloat(double d, bool single = false)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) throw new RuleGoException("json: unsupported value: " + (double.IsNaN(d) ? "NaN" : d > 0 ? "+Inf" : "-Inf"));
        var abs = Math.Abs(d);
        if (abs != 0 && (abs < 1e-6 || abs >= 1e21))
        {
            var s = (single ? ((float)d).ToString("E8", CultureInfo.InvariantCulture) : null) ?? d.ToString("R", CultureInfo.InvariantCulture);
            if (single) s = ((float)d).ToString("R", CultureInfo.InvariantCulture);
            var e = s.IndexOf('E');
            if (e < 0) return s;
            var exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
            return $"{s[..e]}e{(exp < 0 ? "-" : "+")}{(exp < 0 ? Math.Abs(exp).ToString() : exp.ToString("00"))}";
        }
        return FormatPlain(d, single);
    }

    /// <summary>strconv.FormatFloat(d, 'f', -1, bits).</summary>
    internal static string FormatPlain(double d, bool single = false)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsInfinity(d)) return d > 0 ? "+Inf" : "-Inf";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        var s = single ? ((float)d).ToString("R", CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture);
        var e = s.IndexOf('E');
        if (e < 0) return s;
        var exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
        var neg = s[0] == '-';
        var mantissa = s[(neg ? 1 : 0)..e];
        var dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "");
        var point = (dot < 0 ? mantissa.Length : dot) + exp;
        var r = point <= 0 ? "0." + new string('0', -point) + digits
            : point >= digits.Length ? digits + new string('0', point - digits.Length)
            : digits[..point] + "." + digits[point..];
        return neg ? "-" + r : r;
    }
}

internal sealed record JsonProp(string Name, PropertyInfo Info, bool OmitEmpty);

internal static class JsonProps
{
    private static readonly ConcurrentDictionary<Type, JsonProp[]> Cache = new();

    public static JsonProp[] Of(Type type) => Cache.GetOrAdd(type, static t =>
    {
        // Base class properties first, matching Go's embedded-struct field order.
        var chain = new Stack<Type>();
        for (var b = t; b is not null && b != typeof(object); b = b.BaseType) chain.Push(b);
        return [.. chain.SelectMany(c => c.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is { IsPublic: true } && p.GetCustomAttribute<JsonSkipAttribute>() is null
                && p.Name is not ("EqualityContract" or "Hops"))
            .Select(p => new JsonProp(NameOf(p), p, p.GetCustomAttribute<OmitEmptyAttribute>() is not null || (t == typeof(StatusInfo) && p.Name == "Message")))];
    });

    public static string NameOf(PropertyInfo p) => p.GetCustomAttribute<JsonNameAttribute>()?.Name ?? Str.ToLowerFirst(p.Name);
}

internal static class GoTypes
{
    /// <summary>The Go type name the visual editor expects for a CLR property type.</summary>
    public static string Name(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return "string";
        if (t == typeof(bool)) return "bool";
        if (t == typeof(int)) return "int";
        if (t == typeof(long)) return "int64";
        if (t == typeof(uint)) return "uint";
        if (t == typeof(ulong)) return "uint64";
        if (t == typeof(short)) return "int16";
        if (t == typeof(ushort)) return "uint16";
        if (t == typeof(byte)) return "uint8";
        if (t == typeof(double)) return "float64";
        if (t == typeof(float)) return "float32";
        if (t == typeof(TimeSpan)) return "Duration";
        if (t == typeof(object)) return "";
        if (t.IsAssignableTo(typeof(IDictionary))) return "map";
        if (t.IsArray || t.IsAssignableTo(typeof(IList))) return "array";
        return t.IsEnum ? "string" : "struct";
    }
}

public static class GoTime
{
    private static readonly System.Buffers.SearchValues<char> DurationNumber = System.Buffers.SearchValues.Create("0123456789.");

    public static string Rfc3339(DateTimeOffset t)
    {
        var frac = (t.Ticks % TimeSpan.TicksPerSecond).ToString("0000000").TrimEnd('0');
        var zone = t.Offset == TimeSpan.Zero ? "Z" : t.ToString("zzz", CultureInfo.InvariantCulture);
        return t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + (frac.Length > 0 ? "." + frac : "") + zone;
    }

    /// <summary>time.ParseDuration.</summary>
    public static TimeSpan ParseDuration(string s)
    {
        if (!TryParseDuration(s, out var d)) throw new RuleGoException($"time: invalid duration \"{s}\"");
        return d;
    }

    public static bool TryParseDuration(string? s, out TimeSpan result)
    {
        result = default;
        if (string.IsNullOrEmpty(s)) return false;
        var span = s.AsSpan();
        var neg = span[0] == '-';
        if (span[0] is '-' or '+') span = span[1..];
        if (span is "0") return true;
        if (span.IsEmpty) return false;
        double ns = 0;
        while (!span.IsEmpty)
        {
            var n = span.IndexOfAnyExcept(DurationNumber);
            if (n <= 0 || !double.TryParse(span[..n], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)) return false;
            span = span[n..];
            var u = span.IndexOfAny(DurationNumber);
            var unit = u < 0 ? span : span[..u];
            double scale = unit switch { "ns" => 1, "us" or "µs" or "μs" => 1e3, "ms" => 1e6, "s" => 1e9, "m" => 60e9, "h" => 3600e9, _ => 0 };
            if (scale == 0) return false;
            ns += v * scale;
            span = u < 0 ? default : span[u..];
        }
        result = TimeSpan.FromTicks((long)Math.Round((neg ? -ns : ns) / 100));
        return true;
    }
}
