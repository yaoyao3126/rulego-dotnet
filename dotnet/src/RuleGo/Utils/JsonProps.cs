using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
namespace RuleGo.Utils;

internal sealed record JsonProp(string Name, PropertyInfo Info, bool OmitEmpty);

/// <summary>The JSON-visible properties of a type, in Go's field order, with their JSON names.</summary>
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

/// <summary>Go's names for CLR types.</summary>
internal static class GoTypes
{
    private static readonly Dictionary<Type, string> Scalars = new()
    {
        [typeof(string)] = "string", [typeof(bool)] = "bool", [typeof(int)] = "int", [typeof(long)] = "int64", [typeof(uint)] = "uint",
        [typeof(ulong)] = "uint64", [typeof(short)] = "int16", [typeof(ushort)] = "uint16", [typeof(sbyte)] = "int8", [typeof(byte)] = "uint8",
        [typeof(double)] = "float64", [typeof(float)] = "float32",
    };

    /// <summary>The kind name the visual editor expects for a CLR property type: scalars by Go name, else map, array, struct.</summary>
    public static string Name(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (Scalars.TryGetValue(t, out var name)) return name;
        if (t == typeof(TimeSpan)) return "Duration";
        if (t == typeof(object)) return "";
        if (t.IsAssignableTo(typeof(IDictionary))) return "map";
        if (t.IsArray || t.IsAssignableTo(typeof(IList))) return "array";
        return t.IsEnum ? "string" : "struct";
    }

    /// <summary>Runtime values come from JSON, templates and expressions, where long stands for Go's int.</summary>
    private static readonly Dictionary<Type, string> ValueNames = new()
    {
        [typeof(bool)] = "bool", [typeof(string)] = "string", [typeof(long)] = "int", [typeof(int)] = "int", [typeof(double)] = "float64",
        [typeof(float)] = "float32", [typeof(byte[])] = "[]uint8", [typeof(long[])] = "[]int",
    };

    /// <summary>The Go type of a runtime value, as fmt's %T prints it and expr-lang reports it; callers spell nil their own way.</summary>
    public static string OfValue(object v) => v switch
    {
        _ when ValueNames.TryGetValue(v.GetType(), out var name) => name,
        IReadOnlyDictionary<string, string> => "map[string]string",
        IDictionary => "map[string]interface {}",
        IList => "[]interface {}",
        Delegate => "func",
        _ => v.GetType().Name,
    };

    /// <summary>The type as Go spells it in errors: "[]int", "map[string]int", a struct by its name (Go adds its package).</summary>
    public static string Spelled(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (Scalars.TryGetValue(t, out var name)) return name;
        if (t == typeof(object)) return "interface {}";
        if (GoJson.GetGeneric(t, typeof(IDictionary<,>)) is [var k, var v]) return $"map[{Spelled(k)}]{Spelled(v)}";
        if (t.IsArray) return "[]" + Spelled(t.GetElementType()!);
        return GoJson.GetGeneric(t, typeof(IList<>)) is [var e] ? "[]" + Spelled(e) : t.Name;
    }
}
