using System.Collections;
using Node = RuleGo.Utils.ExprNode;
using System.Text.RegularExpressions;
namespace RuleGo.Utils;

/// <summary>A compiled expression in the expr-lang language (https://expr-lang.org).</summary>
public sealed class ExprProgram
{
    internal delegate object? Eval(Scope s);

    private readonly Eval _root;
    private ExprProgram(Eval root) => _root = root;

    /// <summary>Compiles an expression. Throws <see cref="RuleGoException"/> on a syntax or static type error.</summary>
    public static ExprProgram Compile(string source) => new(new ExprParser(source).ParseProgram());

    /// <summary>Evaluates against the environment; undefined names are null.</summary>
    public object? Run(IReadOnlyDictionary<string, object?> env) => _root(new Scope(env));

    internal sealed class Scope(IReadOnlyDictionary<string, object?> env, Scope? parent = null)
    {
        public readonly IReadOnlyDictionary<string, object?> Env = env;
        public string? Name;
        public object? Value;
        public bool IsPredicate;
        public int Index;
        public object? Item, Acc;
        public readonly Scope? Parent = parent;

        public Scope Let(string name, object? value) => new(Env, this) { Name = name, Value = value };
        public Scope Predicate() => new(Env, this) { IsPredicate = true };
        public Scope NearestPredicate()
        {
            for (var s = this; s is not null; s = s.Parent) if (s.IsPredicate) return s;
            throw new RuleGoException("cannot use pointer accessor outside predicate");
        }
        public object? Lookup(string name)
        {
            for (var s = this; s is not null; s = s.Parent) if (s.Name == name) return s.Value;
            return Env.TryGetValue(name, out var v) ? v : null;
        }
    }
}

internal sealed class ExprParser
{

    private static readonly Dictionary<string, (int Prec, bool Right)> Binary = new()
    {
        ["|"] = (0, false), ["or"] = (10, false), ["||"] = (10, false), ["and"] = (15, false), ["&&"] = (15, false),
        ["=="] = (20, false), ["!="] = (20, false), ["<"] = (20, false), [">"] = (20, false), ["<="] = (20, false), [">="] = (20, false),
        ["in"] = (20, false), ["matches"] = (20, false), ["contains"] = (20, false), ["startsWith"] = (20, false), ["endsWith"] = (20, false),
        [".."] = (25, false), ["+"] = (30, false), ["-"] = (30, false), ["*"] = (60, false), ["/"] = (60, false), ["%"] = (60, false),
        ["**"] = (100, true), ["^"] = (100, true), ["??"] = (500, false),
    };
    private static readonly HashSet<string> PredicateFuncs =
        ["all", "none", "any", "one", "filter", "map", "find", "findIndex", "findLast", "findLastIndex", "count", "sum", "groupBy", "sortBy", "reduce"];

    private readonly string _src;
    private readonly List<Token> _toks;
    private int _i;
    private int _depth;

    public ExprParser(string src) { _src = src; _toks = ExprLexer.Lex(src); }

    private RuleGoException Err(string m, int pos) => ExprError.At(_src, m, pos);

    private Token Cur => _toks[_i];
    private bool Is(string t) => Cur.Kind is Tok.Op or Tok.Bracket && Cur.Text == t;
    private bool Accept(string t) { if (!Is(t)) return false; _i++; return true; }
    private void Expect(string t) { if (!Accept(t)) throw Unexpected(); }
    private RuleGoException Unexpected() => Err(Cur.Kind switch
    {
        Tok.Eof => "unexpected token EOF",
        Tok.Op => $"unexpected token Operator(\"{Cur.Text}\")",
        Tok.Bracket => $"unexpected token Bracket(\"{Cur.Text}\")",
        Tok.Ident => $"unexpected token Identifier(\"{Cur.Text}\")",
        _ => $"unexpected token {Cur.Kind}(\"{Cur.Text}\")",
    }, Cur.Pos);

    public ExprProgram.Eval ParseProgram()
    {
        var n = Sequence();
        if (Cur.Kind != Tok.Eof) throw Unexpected();
        return n.Eval;
    }

    private Node Sequence()
    {
        var n = Expression(0);
        while (Accept(";"))
        {
            if (Cur.Kind == Tok.Eof || Is("}") || Is(")")) break;
            var (a, b) = (n, Expression(0));
            n = new(s => { a.Eval(s); return b.Eval(s); }, b.Kind);
        }
        return n;
    }

    private Node Expression(int prec)
    {
        if (++_depth > 1000) throw Err("compilation failed: expression exceeds maximum allowed nodes", Cur.Pos);
        try
        {
            if (prec == 0 && Is("let")) return Let();
            if (prec == 0 && Is("if")) return Conditional();
            var left = BinaryChain(Unary(), prec);
            return prec == 0 ? Ternary(left) : left;
        }
        finally { _depth--; }
    }

    /// <summary>Operators binding at least as tightly as <paramref name="prec"/>; "not in" and the like negate.</summary>
    private Node BinaryChain(Node left, int prec)
    {
        Node? lastCompared = null;
        while (NextOperator(prec) is var (t, right, negate))
        {
            if (t.Text == "|") { left = Pipe(left); continue; }
            var rhs = Expression(right ? Binary[t.Text].Prec : Binary[t.Text].Prec + 1);
            left = lastCompared is { } middle && IsComparison(t.Text) ? Chain(left, MakeBinary(t, middle, rhs)) : MakeBinary(t, left, rhs);
            if (negate) left = Negated(left);
            lastCompared = IsComparison(t.Text) ? rhs : null;
        }
        return left;
    }

    /// <summary>Consumes the next binary operator (and a "not" before it) if it binds tightly enough.</summary>
    private (Token Op, bool RightAssoc, bool Negate)? NextOperator(int prec)
    {
        var save = _i;
        var negate = Accept("not");
        var t = Cur;
        if (t.Kind == Tok.Op && Binary.TryGetValue(t.Text, out var op) && op.Prec >= prec && (!negate || op.Prec == 20))
        {
            _i++;
            return (t, op.Right, negate);
        }
        if (negate) throw Unexpected();
        _i = save;
        return null;
    }

    private static Node Negated(Node inner) => new(s => !(bool)inner.Eval(s)!, "bool");

    private static bool IsComparison(string op) => op is "<" or ">" or "<=" or ">=";

    /// <summary>"a &lt; b &lt; c" means "a &lt; b &amp;&amp; b &lt; c".</summary>
    private static Node Chain(Node first, Node second) => new(s => (bool)first.Eval(s)! && (bool)second.Eval(s)!, "bool");

    private Node Let()
    {
        Expect("let");
        if (Cur.Kind != Tok.Ident) throw Unexpected();
        var name = Cur.Text; _i++;
        Expect("=");
        var value = Expression(0);
        Expect(";");
        var body = Sequence();
        return new(s => body.Eval(s.Let(name, value.Eval(s))), body.Kind);
    }

    private Node Conditional()
    {
        Expect("if");
        var c = Expression(0);
        Expect("{"); var a = Sequence(); Expect("}");
        Expect("else");
        Node b;
        if (Is("if")) b = Conditional(); else { Expect("{"); b = Sequence(); Expect("}"); }
        return MakeTernary(c, a, b);
    }

    private Node Ternary(Node c)
    {
        while (Accept("?"))
        {
            if (Accept(":")) { var e = Expression(0); var cc = c; c = new(s => cc.Eval(s) is true ? true : e.Eval(s)); continue; }
            var a = Expression(0);
            Expect(":");
            c = MakeTernary(c, a, Expression(0));
        }
        return c;
    }

    private static Node MakeTernary(Node c, Node a, Node b) => new(s => c.Eval(s) switch
    {
        true => a.Eval(s),
        false => b.Eval(s),
        var v => throw new RuleGoException($"interface conversion: interface {{}} is {ExprRuntime.TypeName(v)}, not bool"),
    }, a.Kind == b.Kind ? a.Kind : "");

    private Node Unary()
    {
        var t = Cur;
        if (Accept("not") || Accept("!")) return Not(t);
        if (Accept("-")) { var n = Expression(500); return Postfix(new(s => ExprRuntime.Negate(n.Eval(s)), n.Kind)); }
        if (Accept("+")) return Postfix(Expression(500));
        if (Accept("::")) return Primary();
        if (Accept("(")) { var n = Sequence(); Expect(")"); return Postfix(n); }
        return Primary();
    }

    private Node Not(Token t)
    {
        var n = Expression(50);
        if (n.Kind is not ("" or "bool")) throw Err($"invalid operation: {t.Text} (mismatched type {n.Kind})", t.Pos);
        return new(s => n.Eval(s) is bool b ? !b : throw new RuleGoException("interface conversion: value is not bool"), "bool");
    }

    private Node Primary()
    {
        var t = Cur;
        return Postfix(t.Kind switch
        {
            Tok.Number => Take(new(_ => t.Value, t.Value is long ? "int" : "float64")),
            Tok.String => Take(new(_ => t.Text, "string", Literal: t.Text)),
            Tok.Op when t.Text[0] == '#' => Take(Pointer(t)),
            _ => Operand(t),
        });
    }

    private Node Take(Node n)
    {
        _i++;
        return n;
    }

    /// <summary>#, #index, #acc inside a predicate.</summary>
    private Node Pointer(Token t) => t.Text switch
    {
        "#" => new(s => s.NearestPredicate().Item),
        "#index" => new(s => (long)s.NearestPredicate().Index, "int"),
        "#acc" => new(s => s.NearestPredicate().Acc),
        _ => throw Err($"unknown pointer {t.Text}", t.Pos),
    };

    private Node Operand(Token t)
    {
        if (Is(".") && _toks[_i + 1].Kind == Tok.Ident) return new(s => s.NearestPredicate().Item);
        if (Accept("[")) return ArrayLiteral();
        if (Accept("{")) return MapLiteral();
        if (t.Kind != Tok.Ident) throw Unexpected();
        _i++;
        return Identifier(t);
    }

    private Node Identifier(Token t) => t.Text switch
    {
        "true" => new(_ => true, "bool"),
        "false" => new(_ => false, "bool"),
        "nil" => new(_ => null, "", true),
        "$env" => new(s => s.Env),
        _ when Is("(") => Call(t, null),
        _ => new(s => s.Lookup(t.Text)),
    };

    private Node ArrayLiteral()
    {
        var items = new List<Node>();
        while (!Is("]")) { items.Add(Expression(0)); if (!Accept(",")) break; }
        Expect("]");
        return new(s => items.ConvertAll(n => n.Eval(s)), "array");
    }

    private Node MapLiteral()
    {
        var items = new List<(ExprProgram.Eval K, ExprProgram.Eval V)>();
        while (!Is("}"))
        {
            ExprProgram.Eval key;
            var t = Cur;
            if (t.Kind is Tok.String or Tok.Ident or Tok.Number || (t.Kind == Tok.Op && ExprLexer.WordOps.Contains(t.Text))) { _i++; key = _ => t.Text; }
            else if (Accept("(")) { key = Sequence().Eval; Expect(")"); }
            else throw Err("a map key must be a quoted string, a number, a identifier, or an expression enclosed in parentheses", t.Pos);
            Expect(":");
            items.Add((key, Expression(0).Eval));
            if (!Accept(",")) break;
        }
        Expect("}");
        return new(s => items.ToDictionary(p => Str.ToString(p.K(s)), p => p.V(s)), "map");
    }

    private Node Pipe(Node left)
    {
        var t = Cur;
        if (t.Kind != Tok.Ident) throw Unexpected();
        _i++;
        return Postfix(Is("(") ? Call(t, left) : throw Unexpected());
    }

    private Node Call(Token name, Node? piped)
    {
        Expect("(");
        var predicate = PredicateFuncs.Contains(name.Text);
        var args = Arguments(piped, predicate);
        if (predicate) return PredicateCall(name, args);
        var evals = args.ConvertAll(a => a.Eval);
        if (ExprBuiltins.Table.TryGetValue(name.Text, out var builtin)) return BuiltinCall(name, builtin, evals);
        return new(s => ExprRuntime.Invoke(s.Lookup(name.Text), evals, s, name.Text));
    }

    /// <summary>The arguments up to ")"; a piped value comes first, and a predicate's second argument may be a {block}.</summary>
    private List<Node> Arguments(Node? piped, bool predicate)
    {
        var args = new List<Node>();
        if (piped is { } p) args.Add(p);
        while (!Is(")"))
        {
            args.Add(predicate && args.Count == 1 ? Predicate() : Expression(0));
            if (!Accept(",")) break;
        }
        Expect(")");
        return args;
    }

    private Node PredicateCall(Token name, List<Node> args)
    {
        if (args.Count < (name.Text is "count" or "sum" ? 1 : 2)) throw Err($"not enough arguments to call {name.Text}", name.Pos);
        return new(ExprBuiltins.Predicate(name.Text, args.ConvertAll(a => a.Eval)));
    }

    /// <summary>A callable supplied by the environment shadows the builtin of the same name.</summary>
    private Node BuiltinCall(Token name, ExprBuiltins.Builtin b, List<ExprProgram.Eval> evals)
    {
        if (evals.Count < b.Min || evals.Count > b.Max) throw Err($"invalid number of arguments for {name.Text} (expected {b.Min}, got {evals.Count})", name.Pos);
        return new(s => s.Env.TryGetValue(name.Text, out var f) && f is Delegate d
            ? ExprRuntime.Invoke(d, evals, s, name.Text)
            : b.Fn([.. evals.Select(e => e(s))]), b.Result);
    }

    private Node Predicate()
    {
        if (!Accept("{")) return Expression(0);
        var n = Sequence();
        Expect("}");
        return n;
    }

    private Node Postfix(Node n)
    {
        while (true)
        {
            if (Is(".") || Is("?.")) n = Member(n);
            else if (Accept("[")) n = Index(n, false);
            else return n;
        }
    }

    /// <summary>.name, ?.name, .method(args), ?.[index].</summary>
    private Node Member(Node target)
    {
        var optional = Cur.Text == "?.";
        if (target.IsNil) throw Err("type nil has no fields", Cur.Pos);
        _i++;
        if (optional && Accept("[")) return Index(target, true);
        var t = Cur;
        if (t.Kind != Tok.Ident && !(t.Kind == Tok.Op && char.IsLetter(t.Text[0]))) throw Unexpected();
        _i++;
        return Accept("(") ? MethodCall(target, t.Text, optional) : new(s => Field(target.Eval(s), t.Text, optional));
    }

    private static object? Field(object? v, string name, bool optional) => v is null && optional ? null : ExprRuntime.Fetch(v, name);

    private Node MethodCall(Node target, string name, bool optional)
    {
        var args = new List<ExprProgram.Eval>();
        while (!Is(")")) { args.Add(Expression(0).Eval); if (!Accept(",")) break; }
        Expect(")");
        return new(s => target.Eval(s) is var v && v is null && optional ? null : ExprRuntime.InvokeMember(v, name, args, s));
    }

    private Node Index(Node target, bool optional)
    {
        if (Accept(":"))
        {
            var to = Is("]") ? default(Node?) : Expression(0);
            Expect("]");
            return new(s => ExprRuntime.Slice(target.Eval(s), null, to?.Eval(s)));
        }
        var from = Expression(0);
        if (Accept(":"))
        {
            var to = Is("]") ? default(Node?) : Expression(0);
            Expect("]");
            return new(s => ExprRuntime.Slice(target.Eval(s), from.Eval(s), to?.Eval(s)));
        }
        if (target.Kind == "string") throw Err($"type string[{(from.Kind.Length == 0 ? "interface {}" : from.Kind)}] is undefined", Cur.Pos);
        Expect("]");
        return new(s =>
        {
            var v = target.Eval(s);
            return v is null && optional ? null : ExprRuntime.Fetch(v, from.Eval(s));
        });
    }

    private Node MakeBinary(Token t, Node a, Node b) => ExprOperators.Make(t.Text, a, b, m => Err(m, t.Pos));
}
