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
    private readonly ConcurrentBag<Vm> _pool = [];

    private sealed class Deadline : Constraint
    {
        private CancellationTokenSource? _cts;
        public override void Check() { if (_cts is { IsCancellationRequested: true }) throw new RuleGoException("execution timeout"); }
        public override void Reset() { }
        public void Start(TimeSpan t) => _cts = t > TimeSpan.Zero ? new CancellationTokenSource(t) : null;
        public void Stop() { _cts?.Dispose(); _cts = null; }
    }

    private sealed record Vm(JsVm Engine, Deadline Deadline);

    public JsEngine(Config config, string script, IReadOnlyDictionary<string, object?>? vars = null)
    {
        (_config, _vars) = (config, vars);
        _script = Prepare(script, "");
        foreach (var (k, v) in config.Udf ?? [])
        {
            var src = v as string ?? (v is Script { Type: ScriptTypes.Js or ScriptTypes.All } s ? s.Content as string : null);
            if (src is not null) _udfs[k] = Prepare(src, k);
        }
    }

    private static Prepared<Acornima.Ast.Script> Prepare(string src, string name)
    {
        try { return JsVm.PrepareScript(src, name.Length == 0 ? null : name, strict: true); }
        catch (ScriptPreparationException e) when (e.InnerException is Acornima.ParseErrorException p)
        {
            throw new RuleGoException($"SyntaxError: {(name.Length == 0 ? "(anonymous)" : name)}: Line {p.LineNumber}:{p.Column + 1} {p.Description}", e);
        }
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
        });
        foreach (var (k, v) in _vars ?? new Dict()) engine.SetValue(k, ToJs(engine, v));
        var props = _config.Properties.Values();
        if (props.Count > 0) engine.SetValue(Keys.Global, ToJs(engine, props));
        foreach (var (k, v) in _config.Udf ?? [])
        {
            try
            {
                if (_udfs.TryGetValue(k, out var p)) engine.Execute(p);
                else if (v is Script s)
                {
                    if (s.Type is ScriptTypes.Js or ScriptTypes.All && s.Content is not null)
                        Register(engine, k.Replace(ScriptTypes.Js + ScriptTypes.FuncSeparator, ""), s.Content);
                }
                else Register(engine, k, v);
            }
            catch (Exception e) when (e is JavaScriptException or RuleGoException) { _config.Logger?.Error($"parse js script={k} error: {e.Message}"); }
        }
        deadline.Start(_config.ScriptMaxExecutionTime);
        try { engine.Execute(_script); }
        catch (Exception e) when (e is JavaScriptException or RuleGoException) { _config.Logger?.Error($"js vm error: {e.Message}"); }
        finally { deadline.Stop(); }
        return new(engine, deadline);
    }

    private static void Register(JsVm engine, string name, object? value)
    {
        if (value is not Delegate d) { engine.SetValue(name, ToJs(engine, value)); return; }
        var ps = d.GetType().GetMethod("Invoke")!.GetParameters();
        engine.SetValue(name, new ClrFunction(engine, name, (_, args) =>
        {
            var call = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
                call[i] = ps.Length == 1 && ps[0].ParameterType == typeof(object?[]) ? args.Select(a => FromJs(a)).ToArray()
                    : i < args.Length ? Maps.ConvertTo(FromJs(args[i]), ps[i].ParameterType) : null;
            try { return ToJs(engine, d.DynamicInvoke(call)); }
            catch (System.Reflection.TargetInvocationException e) { throw new JavaScriptException(engine.Intrinsics.Error, e.InnerException!.Message); }
        }));
    }

    public object? Execute(IRuleContext? ctx, string functionName, params object?[] args)
    {
        var vm = Rent();
        try
        {
            if (ctx is not null) vm.Engine.SetValue("$ctx", ctx);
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
            vm.Engine.SetValue("$ctx", JsValue.Null);
            _pool.Add(vm);
        }
    }

    private static string Describe(JavaScriptException e) =>
        e.Error is Jint.Native.Error.ErrorInstance err ? $"{err.Get("name")}: {err.Get("message")}" : e.Error.ToString();

    public void Stop() { }

    /// <summary>Plain data becomes native JS objects, so scripts mutate copies and array methods work.</summary>
    internal static JsValue ToJs(JsVm engine, object? value)
    {
        switch (value)
        {
            case null: return JsValue.Null;
            case JsValue v: return v;
            case string s: return new JsString(s);
            case bool b: return b ? JsBoolean.True : JsBoolean.False;
            case double d: return new JsNumber(d);
            case int or long or float or short or byte or uint or ulong: return new JsNumber(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            case byte[] bytes: return engine.Intrinsics.Uint8Array.Construct([.. bytes]);
            case IEnumerable<KeyValuePair<string, object?>> m:
                var obj = new JsObject(engine);
                foreach (var (k, v) in m) obj.FastSetDataProperty(k, ToJs(engine, v));
                return obj;
            case IEnumerable<KeyValuePair<string, string>> m:
                var so = new JsObject(engine);
                foreach (var (k, v) in m) so.FastSetDataProperty(k, new JsString(v));
                return so;
            case IList l: return new JsArray(engine, [.. l.Cast<object?>().Select(x => ToJs(engine, x))]);
            default: return JsValue.FromObject(engine, value);
        }
    }

    internal static object? FromJs(JsValue v, int depth = 0)
    {
        if (depth > 200) throw new RuleGoException("cyclic or too deeply nested JavaScript value");
        if (v.IsNull() || v.IsUndefined()) return null;
        if (v.IsBoolean()) return v.AsBoolean();
        if (v.IsString()) return v.AsString();
        if (v.IsNumber())
        {
            var d = v.AsNumber();
            // goja exports integral numbers as int64.
            return d == Math.Truncate(d) && Math.Abs(d) < 9.007199254740992E15 && !(d == 0 && double.IsNegative(d)) ? (long)d : d;
        }
        if (v.IsDate()) return new DateTimeOffset(v.AsDate().ToDateTime().ToUniversalTime());
        if (v is JsArray a) return a.Select(x => FromJs(x, depth + 1)).ToList();
        if (v is JsTypedArray ta) { var r = new byte[ta.Length]; for (uint i = 0; i < ta.Length; i++) r[i] = (byte)ta[i].AsNumber(); return r; }
        if (v is Function) return v;
        if (v is ObjectWrapper w) return w.Target;
        if (v is Jint.Native.Object.ObjectInstance o)
        {
            var m = new Dict();
            foreach (var (k, p) in o.GetOwnProperties())
                if (p.Enumerable && k.IsString()) m[k.AsString()] = FromJs(o.Get(k), depth + 1);
            return m;
        }
        return v.ToObject();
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
