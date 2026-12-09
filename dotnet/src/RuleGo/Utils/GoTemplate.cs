using System.Collections;
namespace RuleGo.Utils;

/// <summary>
/// Go's text/template: pipelines, if/else if/else, with, range (with break/continue and else), variables,
/// define/template/block, comments and trim markers, with the predefined functions plus the caller's.
/// Parsing is <see cref="TemplateParser"/>; this class executes the tree.
/// </summary>
public sealed class GoTemplate
{
    private readonly TemplateTree _tree;
    private readonly Dictionary<string, object> _funcs;

    private GoTemplate(string src, Dictionary<string, object> funcs)
    {
        _funcs = funcs;
        _tree = TemplateParser.Parse(src, name => funcs.ContainsKey(name) || GoTemplateBuiltins.IsDefined(name));
    }

    public static GoTemplate Parse(string src, Dictionary<string, object> funcs) => new(src, funcs);

    public string Execute(object? data)
    {
        var run = new Run(this, new StringBuilder());
        run.Nodes(_tree.Root, data, Scope.Root(data));
        return run.Output.ToString();
    }

    /// <summary>Variables: each control structure opens a scope; "=" assigns where the variable was declared.</summary>
    private sealed class Scope(Scope? parent)
    {
        private readonly Dictionary<string, object?> _vars = [];

        public static Scope Root(object? dot)
        {
            var root = new Scope(null);
            root.Declare("$", dot);
            return root;
        }

        public void Declare(string name, object? value) => _vars[name] = value;

        public void Assign(string name, object? value) => Owner(name)._vars[name] = value;

        public object? Get(string name) => Owner(name)._vars[name];

        private Scope Owner(string name)
        {
            for (var s = this; s is not null; s = s.Parent)
                if (s._vars.ContainsKey(name)) return s;
            throw new RuleGoException($"template: undefined variable \"{name}\"");
        }

        private Scope? Parent => parent;
    }

    /// <summary>What a list of nodes ends with: running on, or a {{break}} / {{continue}} for the enclosing range.</summary>
    private enum Flow { Next, Break, Continue }

    /// <summary>One execution: the output and the template's definitions and functions.</summary>
    private sealed class Run(GoTemplate template, StringBuilder output)
    {
        public StringBuilder Output => output;

        public Flow Nodes(List<TemplateNode> nodes, object? dot, Scope scope)
        {
            foreach (var node in nodes)
            {
                var flow = Node(node, dot, scope);
                if (flow != Flow.Next) return flow;
            }
            return Flow.Next;
        }

        private Flow Node(TemplateNode node, object? dot, Scope scope)
        {
            switch (node)
            {
                case TextNode t: output.Append(t.Value); return Flow.Next;
                case ActionNode a: Print(a.Pipe, dot, scope); return Flow.Next;
                case IfNode f: return If(f, dot, scope);
                case RangeNode r: Range(r, dot, scope); return Flow.Next;
                case IncludeNode i: Include(i, dot, scope); return Flow.Next;
                default: return ((LoopNode)node).IsBreak ? Flow.Break : Flow.Continue;
            }
        }

        /// <summary>A declaration prints nothing; a missing value prints "&lt;no value&gt;".</summary>
        private void Print(Pipe pipe, object? dot, Scope scope)
        {
            var v = Eval(pipe, dot, scope);
            if (pipe.Vars.Count == 0) output.Append(v is null ? "<no value>" : GoFmt.V(v));
        }

        private Flow If(IfNode f, object? dot, Scope scope)
        {
            var inner = new Scope(scope);
            var cond = Eval(f.Cond, dot, inner);
            if (GoTemplateBuiltins.IsTrue(cond)) return Nodes(f.Then, f.With ? cond : dot, inner);
            return f.Else is null ? Flow.Next : Nodes(f.Else, dot, inner);
        }

        private void Range(RangeNode r, object? dot, Scope scope)
        {
            var any = false;
            foreach (var (key, value) in Items(Commands(r.Over.Commands, dot, scope)))
            {
                any = true;
                var inner = new Scope(scope);
                DeclareLoopVars(r.Over.Vars, key, value, inner);
                if (Nodes(r.Body, value, inner) == Flow.Break) break;
            }
            if (!any && r.Else is not null) Nodes(r.Else, dot, scope);
        }

        /// <summary>Lists by index, maps by sorted key, an int n as 0..n-1, nil as nothing.</summary>
        private static IEnumerable<(object? Key, object? Value)> Items(object? over) => over switch
        {
            null => [],
            IDictionary m => m.Keys.Cast<object>().OrderBy(k => k.ToString(), StringComparer.Ordinal).Select(k => ((object?)k, m[k])),
            IReadOnlyDictionary<string, string> m => m.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => ((object?)p.Key, (object?)p.Value)),
            IList l => l.Cast<object?>().Select((x, i) => ((object?)(long)i, x)),
            long n => Enumerable.Range(0, (int)Math.Max(0, n)).Select(x => ((object?)(long)x, (object?)(long)x)),
            _ => throw new RuleGoException($"template: range can't iterate over {GoFmt.V(over)}"),
        };

        /// <summary>"range $v :=" binds the element; "range $k, $v :=" the key (or index) and the element.</summary>
        private static void DeclareLoopVars(IReadOnlyList<string> vars, object? key, object? value, Scope scope)
        {
            if (vars is [var only]) scope.Declare(only, value);
            else if (vars is [var k, var v]) { scope.Declare(k, key); scope.Declare(v, value); }
        }

        /// <summary>{{template "name" arg}}: the definition runs with arg as both dot and $.</summary>
        private void Include(IncludeNode include, object? dot, Scope scope)
        {
            var body = template._tree.Defines.GetValueOrDefault(include.Name) ?? throw new RuleGoException($"template: no such template \"{include.Name}\"");
            var arg = include.Arg is null ? null : Eval(include.Arg, dot, scope);
            Nodes(body, arg, Scope.Root(arg));
        }

        private object? Eval(Pipe pipe, object? dot, Scope scope)
        {
            var v = Commands(pipe.Commands, dot, scope);
            foreach (var name in pipe.Vars)
            {
                if (pipe.Declare) scope.Declare(name, v);
                else scope.Assign(name, v);
            }
            return v;
        }

        /// <summary>Each command's result becomes the last argument of the next.</summary>
        private object? Commands(IReadOnlyList<Command> commands, object? dot, Scope scope)
        {
            var v = Command(commands[0], dot, scope, []);
            foreach (var cmd in commands.Skip(1)) v = Command(cmd, dot, scope, [v]);
            return v;
        }

        private object? Command(Command cmd, object? dot, Scope scope, object?[] piped)
        {
            switch (cmd.Args[0])
            {
                case FuncName { Name: "and" or "or" } f: return AndOr(f.Name == "or", cmd, dot, scope, piped);
                case FuncName f: return template.Call(f.Name, [.. cmd.Args.Skip(1).Select(o => Value(o, dot, scope)), .. piped]);
                case Nil: throw new RuleGoException("template: nil is not a command");
            }
            if (cmd.Args.Count > 1 || piped.Length > 0) throw new RuleGoException("template: can't give argument to non-function");
            return Value(cmd.Args[0], dot, scope);
        }

        /// <summary>and/or evaluate their arguments in order and stop at the first false (and) or true (or) one.</summary>
        private object? AndOr(bool isOr, Command cmd, object? dot, Scope scope, object?[] piped)
        {
            var args = cmd.Args.Skip(1).Select(o => (Func<object?>)(() => Value(o, dot, scope))).Concat(piped.Select(p => (Func<object?>)(() => p))).ToList();
            if (args.Count == 0) throw new RuleGoException($"template: wrong number of args for {(isOr ? "or" : "and")}: want at least 1 got 0");
            object? v = null;
            foreach (var arg in args)
            {
                v = arg();
                if (GoTemplateBuiltins.IsTrue(v) == isOr) return v;
            }
            return v;
        }

        private object? Value(Operand operand, object? dot, Scope scope) => operand switch
        {
            Constant c => c.Value,
            Dot => dot,
            Variable v => scope.Get(v.Name),
            SubPipe p => Eval(p.Pipe, dot, scope),
            FieldAccess f => Fields(Value(f.Receiver, dot, scope), f.Names),
            FuncName f => template.Call(f.Name, []),
            _ => null,
        };

        /// <summary>
        /// A missing map key has no value, and neither does a field of it; a field of a nil that is present is an error.
        /// </summary>
        private static object? Fields(object? v, IReadOnlyList<string> names)
        {
            var missing = true;
            foreach (var name in names)
            {
                if (v is { } current) (v, missing) = Field(current, name);
                else if (missing) return null;
                else throw new RuleGoException($"template: nil pointer evaluating {name}");
            }
            return v;
        }

        private static (object? Value, bool Missing) Field(object v, string name)
        {
            if (v is IDictionary d) return d.Contains(name) ? (d[name], false) : (null, true);
            try { return (ExprRuntime.Fetch(v, name), false); }
            catch (RuleGoException) { throw new RuleGoException($"template: can't evaluate field {name} in type {ExprRuntime.TypeName(v)}"); }
        }
    }

    private object? Call(string name, object?[] args) =>
        _funcs.TryGetValue(name, out var f) && f is Delegate d ? CallFunc(name, d, args) : GoTemplateBuiltins.Call(name, args);

    /// <summary>A function the caller registered, with arguments converted to its parameter types.</summary>
    private static object? CallFunc(string name, Delegate d, object?[] a)
    {
        var ps = d.GetType().GetMethod("Invoke")!.GetParameters();
        if (ps.Length != a.Length) throw new RuleGoException($"wrong number of args for {name}: want {ps.Length} got {a.Length}");
        try { return d.DynamicInvoke([.. a.Select((x, i) => Maps.ConvertTo(x, ps[i].ParameterType))]); }
        catch (System.Reflection.TargetInvocationException e) { throw new RuleGoException($"error calling {name}: {e.InnerException!.Message}", e); }
    }
}
