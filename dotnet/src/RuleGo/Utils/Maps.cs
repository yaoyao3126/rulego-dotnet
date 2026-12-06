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

    private static object? Convert(object raw, Type type, string name, List<string> errors)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(object)) return raw;
        DecodeException Bad() => new($"'{name}' expected type '{GoTypes.Name(t)}', got unconvertible type '{GoName(raw)}', value: '{Str.ToString(raw)}'");
        if (t == typeof(string))
            return raw switch
            {
                string s => s,
                bool b => b ? "1" : "0",
                int or long or double or float or uint or ulong or short or byte => Str.ToString(raw),
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                ICollection { Count: 0 } and not IDictionary => "",
                _ => throw Bad(),
            };
        if (t == typeof(bool))
            return raw switch
            {
                bool b => b,
                "" => false,
                string s => Cast.TryParseBool(s, out var pb) ? pb : throw new DecodeException($"cannot parse '{name}' as bool: strconv.ParseBool: parsing \"{s}\": invalid syntax"),
                int or long or double or float or short or byte or uint or ulong => System.Convert.ToDouble(raw, CultureInfo.InvariantCulture) != 0,
                _ => throw Bad(),
            };
        if (t == typeof(TimeSpan))
            return raw switch
            {
                TimeSpan ts => ts,
                string s => GoTime.TryParseDuration(s, out var d) ? d : throw new DecodeException($"error decoding '{name}': time: invalid duration \"{s}\""),
                int or long or double => TimeSpan.FromTicks((long)(System.Convert.ToDouble(raw, CultureInfo.InvariantCulture) / 100)),
                _ => throw Bad(),
            };
        if (t.IsPrimitive)
        {
            try
            {
                var integral = t != typeof(double) && t != typeof(float);
                return raw switch
                {
                    bool b => System.Convert.ChangeType(b ? 1 : 0, t, CultureInfo.InvariantCulture),
                    "" => System.Convert.ChangeType(0, t, CultureInfo.InvariantCulture),
                    string s when integral => System.Convert.ChangeType(ParseInt(s), t, CultureInfo.InvariantCulture),
                    string s => System.Convert.ChangeType(double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture), t, CultureInfo.InvariantCulture),
                    double or float when integral => System.Convert.ChangeType(Math.Truncate(System.Convert.ToDouble(raw)), t, CultureInfo.InvariantCulture),
                    IConvertible => System.Convert.ChangeType(raw, t, CultureInfo.InvariantCulture),
                    _ => throw Bad(),
                };
            }
            catch (FormatException)
            {
                throw new DecodeException($"cannot parse '{name}' as {(t == typeof(double) || t == typeof(float) ? "float" : "int")}: strconv.ParseInt: parsing \"{raw}\": invalid syntax");
            }
            catch (OverflowException) { throw Bad(); }
        }
        if (t.IsEnum) return raw is string es ? Enum.Parse(t, es, true) : Enum.ToObject(t, System.Convert.ToInt32(raw, CultureInfo.InvariantCulture));
        if (t.IsAssignableTo(typeof(IDictionary)))
        {
            if (raw is string or not IEnumerable || (raw is IList { Count: > 0 })) throw new DecodeException($"'{name}' expected a map, got '{GoName(raw)}'");
            var vt = GoJson.GetGeneric(t, typeof(IDictionary<,>))![1];
            var dict = (IDictionary)Activator.CreateInstance(t)!;
            if (raw is IDictionary src)
                foreach (DictionaryEntry e in src) dict[Str.ToString(e.Key)] = e.Value is null ? (vt == typeof(string) ? "" : null) : Convert(e.Value, vt, $"{name}[{e.Key}]", errors);
            else if (raw is IEnumerable<KeyValuePair<string, string>> ro)
                foreach (var e in ro) dict[e.Key] = Convert(e.Value, vt, name, errors);
            return dict;
        }
        if (t.IsArray || t.IsAssignableTo(typeof(IList)))
        {
            var et = t.IsArray ? t.GetElementType()! : GoJson.GetGeneric(t, typeof(IList<>))![0];
            if (et == typeof(byte) && raw is string bs) return Encoding.UTF8.GetBytes(bs);
            // Weak typing: a single value becomes a one-element list; an empty string becomes an empty list.
            var items = raw switch
            {
                "" => [],
                string => [raw],
                IDictionary { Count: 0 } => [],
                IDictionary => [raw],
                IEnumerable e => e.Cast<object?>().ToList(),
                _ => new List<object?> { raw },
            };
            var arr = Array.CreateInstance(et, items.Count);
            for (var i = 0; i < items.Count; i++) arr.SetValue(items[i] is { } item ? Convert(item, et, $"{name}[{i}]", errors) : et == typeof(string) ? "" : null, i);
            if (t.IsArray) return arr;
            var list = (IList)Activator.CreateInstance(t)!;
            foreach (var v in arr) list.Add(v);
            return list;
        }
        if (t.IsInstanceOfType(raw)) return raw;
        if (raw is IDictionary<string, object?> m)
        {
            var obj = Activator.CreateInstance(t)!;
            DecodeInto(m, obj, name, errors);
            return obj;
        }
        throw new DecodeException($"'{name}' expected a map, got '{GoName(raw)}'");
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
