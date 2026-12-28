using System.Collections;
using System.Text.RegularExpressions;
using Jint;
using JsVm = Jint.Engine;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime;
using Jint.Runtime.Interop;
namespace RuleGo.Utils;

/// <summary>Pooled JavaScript engine. Each VM runs one call at a time.</summary>
public sealed partial class JsEngine : IJsEngine
{
    private readonly Config _config;
    private readonly Prepared<Acornima.Ast.Script> _script;
    private readonly Dictionary<string, Prepared<Acornima.Ast.Script>> _udfs = [];
    private readonly IReadOnlyDictionary<string, object?>? _vars;
    private readonly string[] _scopes;
    private readonly ConcurrentBag<Vm> _pool = [];

    /// <summary>
    /// Compiled scripts by name and source, shared by every engine: each JS node compiles all functions and its own script, which
    /// chains running as many instances would repeat. Changed functions keep adding entries, so a full cache starts over.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Name, string Source), Prepared<Acornima.Ast.Script>> Compiled = new();
    private const int MaxCompiled = 1024;

    private sealed class Deadline : Constraint
    {
        private CancellationTokenSource? _cts;
        public override void Check() { if (Expired) throw new RuleGoException("execution timeout"); }
        public override void Reset() { }
        public bool Expired => _cts is { IsCancellationRequested: true };
        public void Start(TimeSpan t) => _cts = t > TimeSpan.Zero ? new CancellationTokenSource(t) : null;
        public void Stop() { _cts?.Dispose(); _cts = null; }
    }

    private sealed record Vm(JsVm Engine, Deadline Deadline)
    {
        /// <summary>The value of $ctx: the running call's context until a script reads it, then the object made for it.</summary>
        public object? Context { get; set; }

        /// <summary>Every message has its own context, and wrapping one takes as long as a short script.</summary>
        public void DefineContext() => Engine.Global.FastSetProperty("$ctx", new Jint.Runtime.Descriptors.GetSetPropertyDescriptor(
            new ClrFunction(Engine, "$ctx", (_, _) => (JsValue)(Context = ToJs(Engine, Context))),
            new ClrFunction(Engine, "$ctx", (_, args) => (JsValue)(Context = args[0])), enumerable: true, configurable: true));
    }

    public JsEngine(Config config, string script, IReadOnlyDictionary<string, object?>? vars = null)
    {
        (_config, _vars, _scopes) = (config, vars, [.. config.StateScopes?.Keys ?? Enumerable.Empty<string>()]);
        _script = Prepare(script, "");
        foreach (var (k, v) in config.Udf ?? [])
        {
            var src = v as string ?? (v is Script { Type: ScriptTypes.Js or ScriptTypes.All } s ? s.Content as string : null);
            if (src is not null) _udfs[k] = Prepare(src, k);
        }
    }

    internal static Prepared<Acornima.Ast.Script> Prepare(string src, string name)
    {
        if (Compiled.TryGetValue((name, src), out var shared)) return shared;
        var script = Compile(src, name);
        if (Compiled.Count >= MaxCompiled) Compiled.Clear();
        return Compiled.GetOrAdd((name, src), script);
    }

    private static Prepared<Acornima.Ast.Script> Compile(string src, string name)
    {
        try { return JsVm.PrepareScript(src, name.Length == 0 ? null : name, strict: true); }
        catch (ScriptPreparationException e) when (e.InnerException is Acornima.ParseErrorException p)
        {
            throw new RuleGoException($"SyntaxError: {(name.Length == 0 ? "(anonymous)" : name)}: Line {p.LineNumber}:{p.Column + 1} {p.Description}", e);
        }
        catch (ScriptPreparationException e) { throw new RuleGoException($"{(name.Length == 0 ? "(anonymous)" : name)}: {e.Message}", e); } // nested too deeply
    }

    private Vm Rent()
    {
        if (_pool.TryTake(out var vm)) return vm;
        var deadline = new Deadline();
        var engine = new JsVm(o =>
        {
            o.Strict();
            o.Constraint(deadline);
            o.LimitRecursion(10_000);
            o.Constraints.StackOverflowGuard = true; // otherwise endless recursion ends the process
            JsMethods? methods = null;
            o.SetTypeConverter(e => methods = new(e));
            o.AddObjectConverter<Delegates>();
            o.SetWrapObjectHandler((_, target, type) => methods!.Wrap(target, type));
            // As in Go, a script can catch what a method throws. Its own timeout it cannot.
            o.CatchClrExceptions(e => !deadline.Expired && !IsScriptError(e));
        });
        vm = new(engine, deadline);
        vm.DefineContext();
        foreach (var (k, v) in _vars ?? new Dict()) engine.SetValue(k, ToJs(engine, v));
        var props = _config.Properties.Values();
        if (props.Count > 0) engine.SetValue(Keys.Global, ToJs(engine, props));
        foreach (var (k, v) in _config.Udf ?? []) LoadUdf(engine, k, v);
        deadline.Start(_config.ScriptMaxExecutionTime);
        try { engine.Execute(_script); }
        catch (Exception e) when (e is RuleGoException || IsScriptError(e)) { _config.Logger?.Error($"js vm error: {e.Message}"); }
        finally { deadline.Stop(); }
        return vm;
    }

    /// <summary>What Jint raises for a failing script, its recursion limit included, and .NET when the stack is nearly used up.</summary>
    private static bool IsScriptError(Exception? e) => e is JintException or InsufficientExecutionStackException;

    /// <summary>A user-defined function: a prepared script, a JS script entry under its bare name, or a CLR value. Failures are logged, not fatal.</summary>
    private void LoadUdf(JsVm engine, string key, object? value)
    {
        try
        {
            if (_udfs.TryGetValue(key, out var prepared)) engine.Execute(prepared);
            else if (value is not Script s) Register(engine, key, value);
            else if (s.Type is ScriptTypes.Js or ScriptTypes.All && s.Content is not null) Register(engine, key.Replace(ScriptTypes.Js + ScriptTypes.FuncSeparator, ""), s.Content);
        }
        catch (Exception e) when (e is RuleGoException || IsScriptError(e)) { _config.Logger?.Error($"parse js script={key} error: {e.Message}"); }
    }

    private static void Register(JsVm engine, string name, object? value) => engine.SetValue(name, value is Delegate d ? Callable(engine, name, d) : ToJs(engine, value));

    /// <summary>A delegate a script finds in a map, on an object or as a result works like a registered one.</summary>
    private sealed class Delegates : IObjectConverter
    {
        public bool TryConvert(JsVm engine, object value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JsValue? result)
        {
            // Jint's own, made from a script's function, takes script values.
            result = value is Delegate d and not Func<JsValue, JsValue[], JsValue> ? Callable(engine, d.Method.Name, d) : null;
            return result is not null;
        }
    }

    private static ClrFunction Callable(JsVm engine, string name, Delegate d)
    {
        var ps = d.GetType().GetMethod("Invoke")!.GetParameters();
        var variadic = ps.Length == 1 && ps[0].ParameterType == typeof(object?[]);
        object?[] Copy(JsValue[] args) => variadic ? [.. args.Select(a => FromJs(a))]
            : [.. ps.Select((p, i) => i < args.Length ? Maps.ConvertTo(FromJs(args[i]), p.ParameterType) : null)];
        return new(engine, name, (_, args) =>
        {
            var (before, call) = (Copy(args), Copy(args));
            Exception error;
            try { return ToJs(engine, d.DynamicInvoke(variadic ? new object?[] { call.ToArray() } : call)); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner) { error = IsScriptError(inner) ? inner : new JavaScriptException(engine.Intrinsics.Error, inner.Message); }
            finally { for (var i = 0; i < Math.Min(args.Length, call.Length); i++) CopyBack(engine, args[i], before[i], call[i]); }
            throw error; // as in JsMethods.Call
        });
    }

    /// <summary>
    /// A Go function works on the script's own map, list or bytes; a .NET one gets a copy. This repeats on the script's object
    /// only what the function changed, so everything else, nested objects included, stays the object the script already holds.
    /// </summary>
    internal static void CopyBack(JsVm engine, JsValue target, object? before, object? after)
    {
        switch (target, before, after)
        {
            case (JsArray or JsTypedArray, IList was, IList now): CopyList(engine, target.AsObject(), was, now); break;
            case (Jint.Native.Object.ObjectInstance o and not JsArray, IDictionary was, IDictionary now): CopyMap(engine, o, was, now); break;
        }
    }

    private static void CopyList(JsVm engine, Jint.Native.Object.ObjectInstance target, IList was, IList now)
    {
        for (var i = 0; i < now.Count; i++) CopyItem(engine, target, i, i < was.Count ? was[i] : Missing, now[i]);
        if (now.Count < was.Count) target.Set("length", now.Count);
    }

    private static void CopyMap(JsVm engine, Jint.Native.Object.ObjectInstance target, IDictionary was, IDictionary now)
    {
        foreach (var key in was.Keys) if (!now.Contains(key)) target.Delete((string)key);
        foreach (DictionaryEntry e in now) CopyItem(engine, target, (string)e.Key, was.Contains(e.Key) ? was[e.Key] : Missing, e.Value);
    }

    private static readonly object Missing = new();

    private static void CopyItem(JsVm engine, Jint.Native.Object.ObjectInstance target, JsValue key, object? before, object? after)
    {
        if (Equals(before, after)) return;
        if ((before, after) is (IDictionary, IDictionary) or (IList, IList)) CopyBack(engine, target.Get(key), before, after);
        else target.Set(key, ToJs(engine, after));
    }

    public object? Execute(IRuleContext? ctx, string functionName, params object?[] args)
    {
        var scopes = ResolveScopes(ctx);
        var vm = Rent();
        try
        {
            vm.Context = ctx;
            if (scopes is not null) SetScopes(vm.Engine, scopes);
            vm.Deadline.Start(_config.ScriptMaxExecutionTime);
            if (vm.Engine.GetValue(functionName) is not Function f) throw new RuleGoException($"{functionName} is not a function");
            var result = vm.Engine.Call(f, JsValue.Undefined, [.. args.Select(a => ToJs(vm.Engine, a))]);
            return FromJs(result);
        }
        catch (JavaScriptException e) { throw new RuleGoException($"{Describe(e)} at {functionName} ({e.Location.Start.Line}:{e.Location.Start.Column + 1})", e); }
        catch (Exception e) when (e is RecursionDepthOverflowException or InsufficientExecutionStackException) { throw new RuleGoException("RangeError: Maximum call stack size exceeded", e); }
        finally
        {
            vm.Deadline.Stop();
            // A pooled VM must neither keep the last message alive nor show its scopes to the next one.
            vm.Context = null;
            if (scopes is not null) SetScopes(vm.Engine, []);
            _pool.Add(vm);
        }
    }

    private Dict? ResolveScopes(IRuleContext? ctx) => _scopes.Length > 0 && ctx is IStateScopeSource source ? source.StateScopes() : null;

    /// <summary>Sets every scope variable; one without a value becomes null.</summary>
    private void SetScopes(JsVm engine, Dict values)
    {
        foreach (var name in _scopes) engine.SetValue(name, ToJs(engine, values.GetValueOrDefault(name)));
    }

    private static string Describe(JavaScriptException e) =>
        e.Error is Jint.Native.Error.ErrorInstance err ? $"{err.Get("name")}: {err.Get("message")}" : e.Error.ToString();

    public void Stop() { }

    private static readonly HashSet<Type> NumberTypes = [typeof(int), typeof(long), typeof(float), typeof(short), typeof(byte), typeof(uint), typeof(ulong)];

    /// <summary>Plain data becomes native JS objects, so scripts mutate copies and array methods work.</summary>
    internal static JsValue ToJs(JsVm engine, object? value) => value switch
    {
        null => JsValue.Null,
        JsValue v => v,
        string s => new JsString(s),
        bool b => b ? JsBoolean.True : JsBoolean.False,
        double d => new JsNumber(d),
        _ when NumberTypes.Contains(value.GetType()) => new JsNumber(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => Composite(engine, value),
    };

    /// <summary>Bytes as a Uint8Array, maps as objects, lists as arrays; any other CLR object wrapped.</summary>
    private static JsValue Composite(JsVm engine, object value)
    {
        // A map that contains itself would otherwise end the process instead of failing the script.
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        return value switch
        {
            byte[] bytes => engine.Intrinsics.Uint8Array.Construct([.. bytes]),
            IEnumerable<KeyValuePair<string, object?>> m => Object(engine, m.Select(p => (p.Key, ToJs(engine, p.Value)))),
            IEnumerable<KeyValuePair<string, string>> m => Object(engine, m.Select(p => (p.Key, (JsValue)new JsString(p.Value)))),
            IList l => new JsArray(engine, [.. l.Cast<object?>().Select(x => ToJs(engine, x))]),
            _ => JsValue.FromObject(engine, value),
        };
    }

    private static JsObject Object(JsVm engine, IEnumerable<(string Key, JsValue Value)> properties)
    {
        var obj = new JsObject(engine);
        foreach (var (k, v) in properties) obj.FastSetDataProperty(k, v);
        return obj;
    }

    internal static object? FromJs(JsValue v, int depth = 0)
    {
        if (depth > 200) throw new RuleGoException("cyclic or too deeply nested JavaScript value");
        return v.Type switch
        {
            Jint.Runtime.Types.Null or Jint.Runtime.Types.Undefined => null,
            Jint.Runtime.Types.Boolean => v.AsBoolean(),
            Jint.Runtime.Types.String => v.AsString(),
            Jint.Runtime.Types.Number when Integral(v.AsNumber()) => (long)v.AsNumber(),
            Jint.Runtime.Types.Number => v.AsNumber(),
            _ => FromObject(v, depth),
        };
    }

    /// <summary>goja exports integral numbers within 2^53 as int64; -0 and fractions stay double.</summary>
    private static bool Integral(double d) => d == Math.Truncate(d) && Math.Abs(d) < 9.007199254740992E15 && !(d == 0 && double.IsNegative(d));

    private static object? FromObject(JsValue v, int depth) => v switch
    {
        _ when v.IsDate() => new DateTimeOffset(v.AsDate().ToDateTime().ToUniversalTime()),
        JsArray a => a.Select(x => FromJs(x, depth + 1)).ToList(),
        JsTypedArray ta => Bytes(ta),
        Function => v,
        ObjectWrapper w => w.Target,
        Jint.Native.Object.ObjectInstance o => Properties(o, depth),
        _ => v.ToObject(),
    };

    private static byte[] Bytes(JsTypedArray ta)
    {
        var r = new byte[ta.Length];
        for (uint i = 0; i < ta.Length; i++) r[i] = (byte)ta[i].AsNumber();
        return r;
    }

    /// <summary>Own enumerable string-keyed properties as a map.</summary>
    private static Dict Properties(Jint.Native.Object.ObjectInstance o, int depth)
    {
        var m = new Dict();
        foreach (var (k, p) in o.GetOwnProperties())
            if (p.Enumerable && k.IsString()) m[k.AsString()] = FromJs(o.Get(k), depth + 1);
        return m;
    }

    [GeneratedRegex(@"\(anonymous\): Line (\d+):(\d+)")]
    private static partial Regex LinePos { get; }

    /// <summary>Adjusts reported line numbers for wrapper lines added around user scripts.</summary>
    public static RuleGoException ShiftErrorLine(RuleGoException err, int lines)
    {
        var m = LinePos.Match(err.Message);
        if (!m.Success || int.Parse(m.Groups[1].Value) + lines is var line && line < 1) return err;
        return new(LinePos.Replace(err.Message, x => $"Line {line}:{x.Groups[2].Value}"), err);
    }

    /// <summary>Compiles a script wrapped in a one-line function header, reporting user-relative line numbers.</summary>
    public static JsEngine Wrapped(Config config, string script, Configuration configuration)
    {
        try { return new(config, script, Components.NodeUtils.GetVars(configuration)); }
        catch (RuleGoException e) { throw ShiftErrorLine(e, -1); }
    }
}
