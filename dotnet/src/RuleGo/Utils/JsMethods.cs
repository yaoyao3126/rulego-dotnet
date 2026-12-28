using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Function;
using Jint.Native.Object;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
namespace RuleGo.Utils;

/// <summary>
/// The host objects a script holds, one instance per VM. As with a registered function, what a method changes in a map, list or
/// bytes argument reaches the script. Jint still picks the overload and converts all other arguments. Every method is called through
/// here, because each may call the script back, and an error must be able to pass through many such calls (see <see cref="Call"/>).
/// </summary>
internal sealed class JsMethods(Jint.Engine engine) : DefaultTypeConverter(engine)
{
    /// <summary>One argument of a running call: the script's value, a copy to compare with, and the copy the method gets.</summary>
    private sealed record Argument(JsValue Source, object Before, object Given)
    {
        /// <summary>The same two copies in each other type an overload asked for.</summary>
        public List<(object? Before, object? Given)> Converted { get; } = [];
    }

    /// <summary>The parameters of each overload of the methods, by name.</summary>
    private static readonly ConcurrentDictionary<Type, Dictionary<string, ParameterInfo[][]>> Methods = new();
    private readonly Jint.Engine _engine = engine;
    private readonly Dictionary<object, Argument> _running = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Type, KeyValuePair<string, GetSetPropertyDescriptor>[]> _properties = [];
    private readonly ConditionalWeakTable<object, Dictionary<string, Function>> _functions = [];

    /// <summary>Wraps a host object as Jint does, with a hidden property in front of each method.</summary>
    public ObjectInstance Wrap(object target, Type? type)
    {
        var wrapper = ObjectWrapper.Create(_engine, target, type);
        if (target is IDictionary) return wrapper; // its properties are its entries
        if (!_properties.TryGetValue(target.GetType(), out var properties))
            _properties[target.GetType()] = properties = [.. Methods.GetOrAdd(target.GetType(), Find).Select(m => KeyValuePair.Create(m.Key, Property(m.Key, m.Value)))];
        foreach (var (name, property) in properties) wrapper.FastSetProperty(name, property);
        return wrapper;
    }

    /// <summary>The methods to put a property in front of, under both spellings Jint accepts (Set and set).</summary>
    private static Dictionary<string, ParameterInfo[][]> Find(Type type)
    {
        var found = new Dictionary<string, ParameterInfo[][]>();
        var methods = type.GetInterfaces().Prepend(type).SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance));
        foreach (var m in methods.Where(m => m.DeclaringType != typeof(object) && !m.IsSpecialName).GroupBy(m => m.Name))
            found[m.Key] = found[char.ToLowerInvariant(m.Key[0]) + m.Key[1..]] = [.. m.Select(x => x.GetParameters())];
        return found;
    }

    private static bool IsRest(ParameterInfo p) => p.IsDefined(typeof(ParamArrayAttribute));

    /// <summary>Whether a parameter can hold a script's map, list or bytes, rather than something made from it.</summary>
    private static bool CanShare(Type t) => t.IsGenericParameter || t.IsAssignableFrom(typeof(Dict)) || t.IsAssignableFrom(typeof(List<object?>)) || IsCollection(t);

    private static bool IsCollection(Type t) =>
        t.IsAssignableTo(typeof(IDictionary)) || t.IsAssignableTo(typeof(IList)) && !typeof(JsValue).IsAssignableFrom(t.GetElementType());

    private static bool Takes(ParameterInfo[] ps, int i, JsValue[] args)
    {
        if (ps.Length == 0 || i < ps.Length - 1 || !IsRest(ps[^1])) return i < ps.Length && CanShare(ps[i].ParameterType);
        // As in C#, a list in the place of the params array is that array.
        return !(args.Length == ps.Length && args[i] is JsArray) && CanShare(ps[^1].ParameterType.GetElementType()!);
    }

    private GetSetPropertyDescriptor Property(string name, ParameterInfo[][] overloads)
    {
        var getter = new ClrFunction(_engine, name, (self, _) => Method(self, name, overloads));
        return new GetSetPropertyDescriptor(getter, JsValue.Undefined, enumerable: false, configurable: false);
    }

    /// <summary>The method as a function, the same one for as long as its object lives.</summary>
    private JsValue Method(JsValue self, string name, ParameterInfo[][] overloads)
    {
        while (self is ObjectInstance o and not ObjectWrapper) self = o.Prototype ?? JsValue.Undefined;
        if (self is not ObjectWrapper { Target: var target }) return JsValue.Undefined;
        var functions = _functions.GetOrCreateValue(target);
        if (functions.TryGetValue(name, out var known)) return known;
        var method = ObjectWrapper.Create(_engine, target).Get(name);
        return functions[name] = new ClrFunction(_engine, name, (self, args) => Call(method, overloads, self, args));
    }

    /// <summary>
    /// Runs a method. Jint and reflection throw its error anew from inside a catch block, which keeps its stack until the error is
    /// finally caught, so nested calls would run out of stack while failing. Here the block ends before the error goes on. A plain
    /// throw also starts the stack trace over, which would otherwise grow, and be copied, at every level.
    /// </summary>
    private JsValue Call(JsValue method, ParameterInfo[][] overloads, JsValue self, JsValue[] args)
    {
        List<Argument> given = [];
        JsValue[] passed = [.. args.Select((a, i) =>
        {
            if (!IsData(a) || !overloads.Any(ps => Takes(ps, i, args))) return a;
            given.Add(new(a, JsEngine.FromJs(a)!, JsEngine.FromJs(a)!));
            return ObjectWrapper.Create(_engine, given[^1].Given);
        })];
        foreach (var a in given) _running[a.Given] = a;
        Exception error;
        try { return _engine.Call(method, self, passed); }
        catch (Exception e) { error = e; }
        finally
        {
            foreach (var a in given)
            {
                _running.Remove(a.Given);
                foreach (var (before, now) in a.Converted.Prepend((a.Before, a.Given))) JsEngine.CopyBack(_engine, a.Source, before, now);
            }
        }
        throw error;
    }

    private static bool IsData(JsValue v) => v is JsArray or JsObject || v is JsTypedArray && v.ToObject() is byte[];

    /// <summary>
    /// A copy in another map or list type is remembered, to find what the method changed in it. Any other type is made from the
    /// script's own value, as Jint does without this class.
    /// </summary>
    public override bool TryConvert(object? value, Type type, IFormatProvider formatProvider, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? converted)
    {
        if (value is null || !_running.TryGetValue(value, out var a)) return base.TryConvert(value, type, formatProvider, out converted);
        if (type.IsInstanceOfType(value)) { converted = value; return true; }
        if (IsCollection(type))
        {
            try
            {
                a.Converted.Add((Maps.ConvertTo(a.Before, type), converted = Maps.ConvertTo(value, type)!));
                return true;
            }
            catch (RuleGoException) { }
        }
        return base.TryConvert(a.Source.ToObject(), type, formatProvider, out converted);
    }
}
