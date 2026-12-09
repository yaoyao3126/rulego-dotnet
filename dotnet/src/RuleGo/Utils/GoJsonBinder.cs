using System.Collections;
namespace RuleGo.Utils;

/// <summary>
/// encoding/json.Unmarshal onto CLR types: parsed JSON (Dict, List, double, string, bool, null) bound to the target,
/// with Go's error text. Field names match case-insensitively; absent and null fields keep their defaults.
/// </summary>
internal static class GoJsonBinder
{
    /// <summary>Where a value sits, for errors: the root struct's name, then ".field", ".key" or ".index" per level.</summary>
    private readonly record struct BindPath(string Root, string Segments, bool AtName)
    {
        public BindPath Name(string name) => new(Root, Segments + "." + name, true);
        public BindPath Index(int i) => new(Root, Segments + "." + i.ToString(CultureInfo.InvariantCulture), false);

        /// <summary>Go 1.27's wording: a struct field or map key is a "Go struct field"; the top level is a "Go value".</summary>
        public string Describe() => Segments.Length == 0 ? "Go value" : (AtName ? "Go struct field " : "") + Root + Segments;
    }

    private delegate object? Binder(object value, Type target, BindPath path);

    private static readonly Dictionary<Type, Binder> Exact = new()
    {
        [typeof(object)] = (v, _, _) => v,
        [typeof(string)] = (v, t, p) => v as string ?? throw Mismatch(v, t, p),
        [typeof(bool)] = (v, t, p) => v as bool? ?? throw Mismatch(v, t, p),
        [typeof(byte[])] = (v, t, p) => v is string s ? Convert.FromBase64String(s) : throw Mismatch(v, t, p),
        [typeof(Metadata)] = ToMetadata,
        [typeof(SharedData)] = (v, t, p) => SharedData.FromJsonString(v as string ?? throw Mismatch(v, t, p)),
    };

    /// <summary>The value for a top-level target; null JSON gives a struct its zero value, as Go's Unmarshal into a variable does.</summary>
    public static object? Bind(object? value, Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        var isStruct = For(target) == ToStruct;
        var bound = Bind(value, type, new BindPath(isStruct ? target.Name : "", "", false));
        return bound ?? (isStruct && type == target ? Activator.CreateInstance(target) : null);
    }

    private static object? Bind(object? value, Type type, BindPath path)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null) return NullFor(type, target);
        return For(target)(value, target, path);
    }

    /// <summary>Null leaves a value type at its zero value and a string empty.</summary>
    private static object? NullFor(Type type, Type target)
    {
        if (target.IsValueType && target == type) return Activator.CreateInstance(type);
        return target == typeof(string) ? "" : null;
    }

    private static Binder For(Type target)
    {
        if (Exact.TryGetValue(target, out var exact)) return exact;
        if (target.IsEnum) return ToEnum;
        if (target.IsPrimitive) return ToNumber;
        if (target.IsAssignableTo(typeof(IDictionary))) return ToMap;
        return target.IsArray || target.IsAssignableTo(typeof(IList)) ? ToList : ToStruct;
    }

    private static Metadata ToMetadata(object value, Type target, BindPath path)
    {
        if (value is not Dict md) throw Mismatch(value, target, path);
        return Metadata.From(md.Select(p => KeyValuePair.Create(p.Key, p.Value as string ?? throw Mismatch(p.Value, typeof(string), path.Name(p.Key)))));
    }

    private static object ToEnum(object value, Type target, BindPath path) => value switch
    {
        double d => Enum.ToObject(target, (int)d),
        string s => Enum.Parse(target, s, true),
        _ => throw Mismatch(value, target, path),
    };

    /// <summary>A number fitting the target: integers must be whole and in range, which Go reports with the value.</summary>
    private static object ToNumber(object value, Type target, BindPath path)
    {
        if (value is not double d) throw Mismatch(value, target, path);
        if (target != typeof(double) && target != typeof(float) && d != Math.Truncate(d)) throw Mismatch(value, target, path, withValue: true);
        try { return Convert.ChangeType(d, target, CultureInfo.InvariantCulture); }
        catch (OverflowException) { throw Mismatch(value, target, path, withValue: true); }
    }

    private static IDictionary ToMap(object value, Type target, BindPath path)
    {
        if (value is not Dict src) throw Mismatch(value, target, path);
        var valueType = GoJson.GetGeneric(target, typeof(IDictionary<,>))![1];
        var dict = (IDictionary)Activator.CreateInstance(target)!;
        foreach (var (k, v) in src) dict[k] = Bind(v, valueType, path.Name(k));
        return dict;
    }

    private static IList ToList(object value, Type target, BindPath path)
    {
        if (value is not List<object?> src) throw Mismatch(value, target, path);
        var elementType = target.IsArray ? target.GetElementType()! : GoJson.GetGeneric(target, typeof(IList<>))![0];
        var items = src.Select((v, i) => Bind(v, elementType, path.Index(i))).ToList();
        if (!target.IsArray) return Fill((IList)Activator.CreateInstance(target)!, items);
        return Fill(Array.CreateInstance(elementType, items.Count), items);
    }

    private static IList Fill(IList list, List<object?> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (list.IsFixedSize) list[i] = items[i];
            else list.Add(items[i]);
        }
        return list;
    }

    private static object ToStruct(object value, Type target, BindPath path)
    {
        if (value is not Dict obj) throw Mismatch(value, target, path);
        var result = Activator.CreateInstance(target)!;
        foreach (var p in JsonProps.Of(target).Where(p => p.Info.CanWrite))
        {
            if (Field(obj, p.Name) is { } v) p.Info.SetValue(result, Bind(v, p.Info.PropertyType, path.Name(p.Name)));
        }
        return result;
    }

    /// <summary>The value under <paramref name="name"/>, matched exactly first, then ignoring case.</summary>
    private static object? Field(Dict obj, string name)
    {
        if (obj.TryGetValue(name, out var v)) return v;
        var key = obj.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        return key is null ? null : obj[key];
    }

    private static RuleGoException Mismatch(object? value, Type target, BindPath path, bool withValue = false)
    {
        var kind = value switch { string => "string", double => "number", bool => "bool", Dict => "object", null => "null", _ => "array" };
        if (withValue) kind += " " + GoJsonWriter.FormatFloat((double)value!);
        return new($"json: cannot unmarshal {kind} into {path.Describe()} of type {GoTypes.Spelled(target)}");
    }
}
