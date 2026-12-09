using System.Collections;
using System.Reflection;
namespace RuleGo.Utils;

public static class Maps
{
    /// <summary>Weakly-typed decode of a map onto an object's properties. Absent keys keep their current values.</summary>
    public static void Decode(object? input, object output)
    {
        if (input is null) return;
        if (input is not IEnumerable<KeyValuePair<string, object?>> pairs) throw new RuleGoException($"expected a map, got '{GoTypes.Name(input.GetType())}'");
        var errors = new List<string>();
        var map = pairs as IDictionary<string, object?> ?? pairs.ToDictionary();
        DecodeInto(map, output, "", errors);
        if (errors.Count > 0)
            throw new RuleGoException($"{errors.Count} error(s) decoding:\n\n{string.Join('\n', errors.Select(e => "* " + e))}");
    }

    private static void DecodeInto(IDictionary<string, object?> map, object output, string path, List<string> errors)
    {
        foreach (var p in JsonProps.Of(output.GetType()))
        {
            if (p.Info.SetMethod is not { IsPublic: true }) continue;
            if (p.Info.GetCustomAttribute<SquashAttribute>() is not null)
            {
                DecodeInto(map, p.Info.GetValue(output)!, path, errors);
                continue;
            }
            if (!map.TryGetValue(p.Name, out var raw))
            {
                var key = map.Keys.FirstOrDefault(k => k.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
                if (key is null) continue;
                raw = map[key];
            }
            if (raw is null) continue;
            var name = path.Length == 0 ? p.Name : $"{path}.{p.Name}";
            try { p.Info.SetValue(output, Convert(raw, p.Info.PropertyType, name, errors)); }
            catch (DecodeException e) { errors.Add(e.Message); }
        }
    }

    private sealed class DecodeException(string message) : Exception(message);

    public static object? ConvertTo(object? raw, Type type)
    {
        var errors = new List<string>();
        try
        {
            var r = raw is null ? null : Convert(raw, type, "", errors);
            return errors.Count == 0 ? r : throw new RuleGoException(string.Join('\n', errors));
        }
        catch (DecodeException e) { throw new RuleGoException(e.Message); }
    }

    /// <summary>One value on its way to a target type; <see cref="Name"/> is its path for error messages.</summary>
    private readonly record struct Conversion(object Raw, Type Type, string Name, List<string> Errors)
    {
        public DecodeException Bad() =>
            new($"'{Name}' expected type '{GoTypes.Name(Type)}', got unconvertible type '{GoName(Raw)}', value: '{Str.ToString(Raw)}'");

        public DecodeException NotAMap() => new($"'{Name}' expected a map, got '{GoName(Raw)}'");
    }

    private static readonly Dictionary<Type, Func<Conversion, object?>> ScalarConverters = new()
    {
        [typeof(object)] = c => c.Raw,
        [typeof(string)] = ToText,
        [typeof(bool)] = c => ToBool(c),
        [typeof(TimeSpan)] = c => ToDuration(c),
    };

    private static readonly HashSet<Type> NumberTypes =
        [typeof(int), typeof(long), typeof(double), typeof(float), typeof(uint), typeof(ulong), typeof(short), typeof(ushort), typeof(byte), typeof(sbyte)];

    private static bool IsNumber(object raw) => NumberTypes.Contains(raw.GetType());

    /// <summary>mapstructure's weak decoding: the target type picks the converter.</summary>
    private static object? Convert(object raw, Type type, string name, List<string> errors)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        var c = new Conversion(raw, t, name, errors);
        if (ScalarConverters.TryGetValue(t, out var scalar)) return scalar(c);
        if (t.IsPrimitive) return ToNumber(c);
        if (t.IsEnum) return raw is string es ? Enum.Parse(t, es, true) : Enum.ToObject(t, System.Convert.ToInt32(raw, CultureInfo.InvariantCulture));
        if (t.IsAssignableTo(typeof(IDictionary))) return ToMap(c);
        if (t.IsArray || t.IsAssignableTo(typeof(IList))) return ToList(c);
        return ToObject(c);
    }

    private static string ToText(Conversion c) => c.Raw switch
    {
        string s => s,
        bool b => b ? "1" : "0",
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ when IsNumber(c.Raw) => Str.ToString(c.Raw),
        _ => throw c.Bad(),
    };

    private static bool ToBool(Conversion c) => c.Raw switch
    {
        bool b => b,
        "" => false,
        string s => Cast.TryParseBool(s, out var pb) ? pb : throw new DecodeException($"cannot parse '{c.Name}' as bool: strconv.ParseBool: parsing \"{s}\": invalid syntax"),
        _ when IsNumber(c.Raw) => System.Convert.ToDouble(c.Raw, CultureInfo.InvariantCulture) != 0,
        _ => throw c.Bad(),
    };

    /// <summary>Strings are Go durations; numbers are nanoseconds, cut to TimeSpan's 100ns ticks (so a bool's 0 or 1ns is zero).</summary>
    private static TimeSpan ToDuration(Conversion c) => c.Raw switch
    {
        TimeSpan ts => ts,
        string s => GoTime.TryParseDuration(s, out var d) ? d : throw new DecodeException($"error decoding '{c.Name}': time: invalid duration \"{s}\""),
        bool => TimeSpan.Zero,
        _ when IsNumber(c.Raw) => TimeSpan.FromTicks((long)(System.Convert.ToDouble(c.Raw, CultureInfo.InvariantCulture) / 100)),
        _ => throw c.Bad(),
    };

    /// <summary>Integers and floats; out of range is an error (Go would wrap).</summary>
    private static object ToNumber(Conversion c)
    {
        var integral = c.Type != typeof(double) && c.Type != typeof(float);
        try { return System.Convert.ChangeType(NumericValue(c, integral), c.Type, CultureInfo.InvariantCulture); }
        catch (FormatException)
        {
            throw new DecodeException($"cannot parse '{c.Name}' as {(integral ? "int" : "float")}: strconv.ParseInt: parsing \"{c.Raw}\": invalid syntax");
        }
        catch (Exception e) when (e is OverflowException or InvalidCastException) { throw c.Bad(); }
    }

    private static object NumericValue(Conversion c, bool integral) => c.Raw switch
    {
        bool b => System.Convert.ToInt32(b),
        "" => 0,
        string s => ParseNumber(s, integral),
        double or float when integral => Math.Truncate(System.Convert.ToDouble(c.Raw, CultureInfo.InvariantCulture)),
        IConvertible => c.Raw,
        _ => throw c.Bad(),
    };

    private static object ParseNumber(string s, bool integral) =>
        integral ? ParseInt(s) : double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static IDictionary ToMap(Conversion c)
    {
        if (c.Raw is string or not IEnumerable || c.Raw is IList { Count: > 0 }) throw c.NotAMap();
        var vt = GoJson.GetGeneric(c.Type, typeof(IDictionary<,>))![1];
        var dict = (IDictionary)Activator.CreateInstance(c.Type)!;
        foreach (var (key, value) in Entries(c.Raw))
            dict[key] = value is null ? NullElement(vt) : Convert(value, vt, $"{c.Name}[{key}]", c.Errors);
        return dict;
    }

    /// <summary>The entries of a map; an empty list counts as an empty map.</summary>
    private static IEnumerable<(string Key, object? Value)> Entries(object raw) => raw switch
    {
        IDictionary d => d.Keys.Cast<object>().Select(k => (Str.ToString(k), d[k])),
        IEnumerable<KeyValuePair<string, string>> ro => ro.Select(e => (e.Key, (object?)e.Value)),
        _ => [],
    };

    /// <summary>A nil element: "" in a string collection, otherwise null.</summary>
    private static string? NullElement(Type elementType) => elementType == typeof(string) ? "" : null;

    private static object ToList(Conversion c)
    {
        var et = c.Type.IsArray ? c.Type.GetElementType()! : GoJson.GetGeneric(c.Type, typeof(IList<>))![0];
        if (et == typeof(byte) && c.Raw is string bs) return Encoding.UTF8.GetBytes(bs);
        var items = ListItems(c.Raw);
        var arr = Array.CreateInstance(et, items.Count);
        for (var i = 0; i < items.Count; i++)
            arr.SetValue(items[i] is { } item ? Convert(item, et, $"{c.Name}[{i}]", c.Errors) : NullElement(et), i);
        if (c.Type.IsArray) return arr;
        var list = (IList)Activator.CreateInstance(c.Type)!;
        foreach (var v in arr) list.Add(v);
        return list;
    }

    /// <summary>Weak typing: a single value (a string, a non-empty map) becomes a one-element list; an empty map an empty list.</summary>
    private static List<object?> ListItems(object raw) => raw switch
    {
        string => [raw],
        IDictionary { Count: 0 } => [],
        IDictionary => [raw],
        IEnumerable e => e.Cast<object?>().ToList(),
        _ => [raw],
    };

    private static object ToObject(Conversion c)
    {
        if (c.Type.IsInstanceOfType(c.Raw)) return c.Raw;
        if (c.Raw is not IDictionary<string, object?> m) throw c.NotAMap();
        var obj = Activator.CreateInstance(c.Type)!;
        DecodeInto(m, obj, c.Name, c.Errors);
        return obj;
    }

    internal static string GoName(object v) => v switch
    {
        Dict or Configuration => "map[string]interface {}",
        List<object?> => "[]interface {}",
        IDictionary => "map",
        IList => "slice",
        _ => GoTypes.Name(v.GetType()),
    };

    /// <summary>Resolves a dotted path through maps and objects; null when any segment is missing.</summary>
    public static object? Get(object? input, string path)
    {
        var fields = path.Split('.');
        var result = input;
        for (var i = 0; i < fields.Length; i++)
        {
            switch (result)
            {
                case null: return null;
                case IDictionary<string, object?> m:
                    if (!m.TryGetValue(fields[i], out result)) return null;
                    break;
                case IReadOnlyDictionary<string, string> sm:
                    if (sm.TryGetValue(fields[i], out var sv)) { result = sv; break; }
                    return sm.TryGetValue(string.Join('.', fields[i..]), out sv) ? sv : null;
                default:
                    result = GetMember(result, fields[i]);
                    if (result is null) return null;
                    break;
            }
        }
        return result;
    }

    private static object? GetMember(object obj, string name)
    {
        var t = obj.GetType();
        if (t.IsPrimitive || obj is string or IEnumerable) return null;
        return JsonProps.Of(t).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || p.Info.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Info.GetValue(obj);
    }

    private static long ParseInt(string s) =>
        s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? long.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
        : long.Parse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
}
