using System.Collections;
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

internal enum Tok { Eof, Ident, Number, String, Op, Bracket }
internal readonly record struct Token(Tok Kind, string Text, object? Value, int Pos);

internal sealed class ExprParser
{
    private readonly record struct Node(ExprProgram.Eval Eval, string Kind = "", bool IsNil = false);

    private static readonly Dictionary<string, (int Prec, bool Right)> Binary = new()
    {
        ["|"] = (0, false), ["or"] = (10, false), ["||"] = (10, false), ["and"] = (15, false), ["&&"] = (15, false),
        ["=="] = (20, false), ["!="] = (20, false), ["<"] = (20, false), [">"] = (20, false), ["<="] = (20, false), [">="] = (20, false),
        ["in"] = (20, false), ["matches"] = (20, false), ["contains"] = (20, false), ["startsWith"] = (20, false), ["endsWith"] = (20, false),
        [".."] = (25, false), ["+"] = (30, false), ["-"] = (30, false), ["*"] = (60, false), ["/"] = (60, false), ["%"] = (60, false),
        ["**"] = (100, true), ["^"] = (100, true), ["??"] = (500, false),
    };
    private static readonly HashSet<string> WordOps = ["or", "and", "in", "not", "matches", "contains", "startsWith", "endsWith", "let", "if", "else"];
    private static readonly HashSet<string> PredicateFuncs =
        ["all", "none", "any", "one", "filter", "map", "find", "findIndex", "findLast", "findLastIndex", "count", "sum", "groupBy", "sortBy", "reduce"];

    private readonly string _src;
    private readonly List<Token> _toks = [];
    private int _i;
    private int _depth;

    public ExprParser(string src) { _src = src; Lex(); }

    private RuleGoException Err(string m, int pos)
    {
        var line = 1; var col = 0;
        for (var i = 0; i < pos && i < _src.Length; i++) if (_src[i] == '\n') { line++; col = 0; } else col++;
        return new($"{m} ({line}:{col + 1})\n | {_src}");
    }

    private void Lex()
    {
        var i = 0;
        while (i < _src.Length)
        {
            var c = _src[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < _src.Length && _src[i + 1] == '/') { while (i < _src.Length && _src[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < _src.Length && _src[i + 1] == '*')
            {
                var e = _src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (e < 0) throw Err("unclosed comment", i);
                i = e + 2; continue;
            }
            if (c is '"' or '\'') { LexString(ref i, c); continue; }
            if (c == '`')
            {
                var e = _src.IndexOf('`', i + 1);
                if (e < 0) throw Err("literal not terminated", i);
                _toks.Add(new(Tok.String, _src[(i + 1)..e], null, i));
                i = e + 1; continue;
            }
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < _src.Length && char.IsAsciiDigit(_src[i + 1]) && !(_toks.Count > 0 && _toks[^1].Kind is Tok.Ident))) { LexNumber(ref i); continue; }
            if (char.IsLetter(c) || c is '_' or '$')
            {
                var s = i;
                while (i < _src.Length && (char.IsLetterOrDigit(_src[i]) || _src[i] is '_' or '$')) i++;
                var w = _src[s..i];
                // A word after "." is a member name even when it spells an operator.
                var member = _toks.Count > 0 && _toks[^1] is { Kind: Tok.Op, Text: "." or "?." };
                _toks.Add(new(WordOps.Contains(w) && !member ? Tok.Op : Tok.Ident, w, null, s));
                continue;
            }
            if ("()[]{}".Contains(c)) { _toks.Add(new(Tok.Bracket, c.ToString(), null, i++)); continue; }
            if (c == '#')
            {
                var s = i++;
                while (i < _src.Length && (char.IsLetterOrDigit(_src[i]) || _src[i] == '_')) i++;
                _toks.Add(new(Tok.Op, _src[s..i], null, s));
                continue;
            }
            var two = i + 1 < _src.Length ? _src.Substring(i, 2) : "";
            if (two is "&&" or "||" or "==" or "!=" or "<=" or ">=" or ".." or "**" or "??" or "?." or "::") { _toks.Add(new(Tok.Op, two, null, i)); i += 2; continue; }
            if ("?:,.;|+-*/%^<>!=".Contains(c)) { _toks.Add(new(Tok.Op, c.ToString(), null, i++)); continue; }
            throw Err($"unrecognized character: U+{(int)c:X4} '{c}'", i);
        }
        _toks.Add(new(Tok.Eof, "EOF", null, _src.Length));
    }

    private void LexString(ref int i, char quote)
    {
        var start = i++;
        var sb = new StringBuilder();
        while (true)
        {
            if (i >= _src.Length || _src[i] == '\n') throw Err("literal not terminated", start);
            var c = _src[i++];
            if (c == quote) break;
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= _src.Length) throw Err("literal not terminated", start);
            c = _src[i++];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case 'x' or 'u' or 'U':
                    var n = c == 'x' ? 2 : c == 'u' ? 4 : 8;
                    if (i + n > _src.Length || !int.TryParse(_src.AsSpan(i, n), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp)) throw Err("unable to unescape string", start);
                    sb.Append(c == 'x' ? ((char)cp).ToString() : char.ConvertFromUtf32(cp));
                    i += n; break;
                case '\\' or '\'' or '"' or '`' or '?': sb.Append(c); break;
                default: throw Err("unable to unescape string", start);
            }
        }
        _toks.Add(new(Tok.String, sb.ToString(), null, start));
    }

    private void LexNumber(ref int i)
    {
        var s = i;
        if (_src[i] == '0' && i + 1 < _src.Length && _src[i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
        {
            var k = char.ToLowerInvariant(_src[i + 1]);
            i += 2;
            while (i < _src.Length && (char.IsAsciiHexDigit(_src[i]) || _src[i] == '_')) i++;
            try { _toks.Add(new(Tok.Number, _src[s..i], Convert.ToInt64(_src[(s + 2)..i].Replace("_", ""), k == 'x' ? 16 : k == 'b' ? 2 : 8), s)); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { throw Err($"bad number syntax: \"{_src[s..i]}\"", s); }
            return;
        }
        var isFloat = false;
        while (i < _src.Length && (char.IsAsciiDigit(_src[i]) || _src[i] == '_')) i++;
        if (i < _src.Length && _src[i] == '.' && !(i + 1 < _src.Length && _src[i + 1] == '.'))
        {
            isFloat = true; i++;
            while (i < _src.Length && (char.IsAsciiDigit(_src[i]) || _src[i] == '_')) i++;
        }
        if (i < _src.Length && _src[i] is 'e' or 'E')
        {
            isFloat = true; i++;
            if (i < _src.Length && _src[i] is '+' or '-') i++;
            while (i < _src.Length && char.IsAsciiDigit(_src[i])) i++;
        }
        if (i < _src.Length && (char.IsLetter(_src[i]) || _src[i] == '_')) throw Err($"bad number syntax: \"{_src[s..(i + 1)]}\"", s);
        var text = _src[s..i].Replace("_", "");
        if (isFloat)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) throw Err("invalid float literal", s);
            _toks.Add(new(Tok.Number, text, d, s));
        }
        else if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l)) _toks.Add(new(Tok.Number, text, l, s));
        else throw Err("integer literal is too large", s);
    }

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
            var left = Unary();
            while (true)
            {
                var negate = false;
                var save = _i;
                if (Is("not")) { _i++; negate = true; }
                if (Cur.Kind != Tok.Op || !Binary.TryGetValue(Cur.Text, out var op) || op.Prec < prec || (negate && op.Prec != 20)) { if (negate) throw Unexpected(); _i = save; break; }
                var t = Cur;
                _i++;
                if (t.Text == "|") { left = Pipe(left); continue; }
                var right = Expression(op.Right ? op.Prec : op.Prec + 1);
                left = MakeBinary(t, left, right);
                if (negate) { var inner = left; left = new(s => !(bool)inner.Eval(s)!, "bool"); }
            }
            if (prec == 0) left = Ternary(left);
            return left;
        }
        finally { _depth--; }
    }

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
        if (Accept("not") || Accept("!"))
        {
            var n = Expression(50);
            if (n.Kind is not ("" or "bool")) throw Err($"invalid operation: {t.Text} (mismatched type {n.Kind})", t.Pos);
            return new(s => n.Eval(s) is bool b ? !b : throw new RuleGoException("interface conversion: value is not bool"), "bool");
        }
        if (Accept("-")) { var n = Expression(500); return Postfix(new(s => ExprRuntime.Negate(n.Eval(s)), n.Kind)); }
        if (Accept("+")) { var n = Expression(500); return Postfix(n); }
        if (Is("::")) { _i++; return Primary(); }
        if (Accept("(")) { var n = Sequence(); Expect(")"); return Postfix(n); }
        return Primary();
    }

    private Node Primary()
    {
        var t = Cur;
        if (t.Kind == Tok.Number) { _i++; var v = t.Value; return Postfix(new(_ => v, v is long ? "int" : "float64")); }
        if (t.Kind == Tok.String) { _i++; return Postfix(new(_ => t.Text, "string")); }
        if (t.Kind == Tok.Op && t.Text[0] == '#')
        {
            _i++;
            return Postfix(t.Text switch
            {
                "#" => new(s => s.NearestPredicate().Item),
                "#index" => new(s => (long)s.NearestPredicate().Index, "int"),
                "#acc" => new(s => s.NearestPredicate().Acc),
                _ => throw Err($"unknown pointer {t.Text}", t.Pos),
            });
        }
        if (Is(".") && _toks[_i + 1].Kind == Tok.Ident) return Postfix(new(s => s.NearestPredicate().Item));
        if (Accept("[")) return Postfix(ArrayLiteral());
        if (Accept("{")) return Postfix(MapLiteral());
        if (t.Kind != Tok.Ident) throw Unexpected();
        _i++;
        switch (t.Text)
        {
            case "true": return Postfix(new(_ => true, "bool"));
            case "false": return Postfix(new(_ => false, "bool"));
            case "nil": return Postfix(new(_ => null, "", true));
            case "$env": return Postfix(new(s => s.Env));
        }
        if (Is("(")) return Postfix(Call(t, null));
        return Postfix(new(s => s.Lookup(t.Text)));
    }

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
            if (t.Kind is Tok.String or Tok.Ident or Tok.Number || (t.Kind == Tok.Op && WordOps.Contains(t.Text))) { _i++; key = _ => t.Text; }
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
        var args = new List<Node>();
        if (piped is { } p) args.Add(p);
        var predicate = PredicateFuncs.Contains(name.Text);
        while (!Is(")"))
        {
            if (predicate && args.Count == 1) args.Add(Predicate()); else args.Add(Expression(0));
            if (!Accept(",")) break;
        }
        Expect(")");
        if (predicate)
        {
            if (args.Count < (name.Text is "count" or "sum" ? 1 : 2)) throw Err($"not enough arguments to call {name.Text}", name.Pos);
            return ExprBuiltins.Predicate(name.Text, args.ConvertAll(a => a.Eval)) is var pe ? new(pe) : default;
        }
        var evals = args.ConvertAll(a => a.Eval);
        if (ExprBuiltins.Table.TryGetValue(name.Text, out var b))
        {
            if (evals.Count < b.Min || evals.Count > b.Max) throw Err($"invalid number of arguments for {name.Text} (expected {b.Min}, got {evals.Count})", name.Pos);
            return new(s =>
            {
                // A callable supplied by the environment shadows the builtin.
                if (s.Env.TryGetValue(name.Text, out var f) && f is Delegate d) return ExprRuntime.Invoke(d, evals, s, name.Text);
                return b.Fn([.. evals.Select(e => e(s))]);
            }, b.Result);
        }
        return new(s => ExprRuntime.Invoke(s.Lookup(name.Text), evals, s, name.Text));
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
            if (Is(".") || Is("?."))
            {
                var optional = Cur.Text == "?.";
                _i++;
                var target = n;
                if (optional && Accept("[")) { n = Index(target, true); continue; }
                var t = Cur;
                if (t.Kind is not (Tok.Ident or Tok.Op) || (t.Kind == Tok.Op && !char.IsLetter(t.Text[0]))) throw Unexpected();
                _i++;
                if (Accept("("))
                {
                    var args = new List<ExprProgram.Eval>();
                    while (!Is(")")) { args.Add(Expression(0).Eval); if (!Accept(",")) break; }
                    Expect(")");
                    n = new(s =>
                    {
                        var v = target.Eval(s);
                        if (v is null && optional) return null;
                        return ExprRuntime.InvokeMember(v, t.Text, args, s);
                    });
                    continue;
                }
                n = new(s =>
                {
                    var v = target.Eval(s);
                    return v is null && optional ? null : ExprRuntime.Fetch(v, t.Text);
                });
                continue;
            }
            if (Accept("[")) { n = Index(n, false); continue; }
            return n;
        }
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
        Expect("]");
        return new(s =>
        {
            var v = target.Eval(s);
            return v is null && optional ? null : ExprRuntime.Fetch(v, from.Eval(s));
        });
    }

    private Node MakeBinary(Token t, Node a, Node b)
    {
        var (l, r) = (a.Eval, b.Eval);
        static bool Num(string k) => k is "" or "int" or "float64";
        bool ok = t.Text switch
        {
            "+" => (Num(a.Kind) && Num(b.Kind)) || (a.Kind is "" or "string" && b.Kind is "" or "string"),
            "-" or "*" or "/" or "**" or "^" => Num(a.Kind) && Num(b.Kind),
            "%" or ".." => a.Kind is "" or "int" && b.Kind is "" or "int",
            "&&" or "and" or "||" or "or" => a.Kind is "" or "bool" && b.Kind is "" or "bool",
            "<" or ">" or "<=" or ">=" => (Num(a.Kind) && Num(b.Kind)) || (a.Kind is "" or "string" && b.Kind is "" or "string"),
            "contains" or "startsWith" or "endsWith" or "matches" => a.Kind is "" or "string" && b.Kind is "" or "string",
            "==" or "!=" => a.Kind.Length == 0 || b.Kind.Length == 0 || a.Kind == b.Kind || (Num(a.Kind) && Num(b.Kind)),
            _ => true,
        };
        if (a.IsNil || b.IsNil) ok = t.Text is "==" or "!=" or "??" or "in";
        if (!ok) throw Err($"invalid operation: {t.Text} (mismatched types {Kind(a)} and {Kind(b)})", t.Pos);
        static string Kind(Node n) => n.IsNil ? "nil" : n.Kind.Length == 0 ? "unknown" : n.Kind;
        static bool Bool(object? v) => v is bool x ? x : throw new RuleGoException($"interface conversion: interface {{}} is {ExprRuntime.TypeName(v)}, not bool");
        static string S(object? v, string op) => v as string ?? throw new RuleGoException($"interface conversion: interface {{}} is {ExprRuntime.TypeName(v)}, not string");
        string arith = a.Kind == "string" || b.Kind == "string" ? "string" : a.Kind == "int" && b.Kind == "int" ? "int" : a.Kind == "float64" || b.Kind == "float64" ? "float64" : "";
        switch (t.Text)
        {
            case "&&" or "and": return new(s => Bool(l(s)) && Bool(r(s)), "bool");
            case "||" or "or": return new(s => Bool(l(s)) || Bool(r(s)), "bool");
            case "??": return new(s => l(s) ?? r(s));
            case "==": return new(s => ExprRuntime.Equal(l(s), r(s)), "bool");
            case "!=": return new(s => !ExprRuntime.Equal(l(s), r(s)), "bool");
            case "<": return new(s => ExprRuntime.Compare(l(s), r(s), "<") < 0, "bool");
            case ">": return new(s => ExprRuntime.Compare(l(s), r(s), ">") > 0, "bool");
            case "<=": return new(s => ExprRuntime.Compare(l(s), r(s), "<=") <= 0, "bool");
            case ">=": return new(s => ExprRuntime.Compare(l(s), r(s), ">=") >= 0, "bool");
            case "+" or "-" or "*" or "%": return new(s => ExprRuntime.Arith(l(s), r(s), t.Text), arith);
            case "/": return new(s => ExprRuntime.ToFloat(l(s)) / ExprRuntime.ToFloat(r(s)), "float64");
            case "**" or "^": return new(s => Math.Pow(ExprRuntime.ToFloat(l(s)), ExprRuntime.ToFloat(r(s))), "float64");
            case "..": return new(s => ExprRuntime.Range(l(s), r(s)), "array");
            case "in": return new(s => ExprRuntime.In(l(s), r(s)), "bool");
            case "contains": return new(s => S(l(s), "contains").Contains(S(r(s), "contains"), StringComparison.Ordinal), "bool");
            case "startsWith": return new(s => S(l(s), "startsWith").StartsWith(S(r(s), "startsWith"), StringComparison.Ordinal), "bool");
            case "endsWith": return new(s => S(l(s), "endsWith").EndsWith(S(r(s), "endsWith"), StringComparison.Ordinal), "bool");
            case "matches":
                if (b.Kind == "string" && b.Eval is var constant && _toks[_i - 1].Kind == Tok.String)
                {
                    Regex re;
                    try { re = new Regex((string)constant(null!)!, RegexOptions.CultureInvariant); }
                    catch (ArgumentException e) { throw Err("error parsing regexp: " + e.Message, t.Pos); }
                    return new(s => re.IsMatch(S(l(s), "matches")), "bool");
                }
                return new(s => Regex.IsMatch(S(l(s), "matches"), S(r(s), "matches"), RegexOptions.CultureInvariant), "bool");
            default: throw Err($"unknown operator ({t.Text})", t.Pos);
        }
    }
}

internal static class ExprRuntime
{
    public static string TypeName(object? v) => v switch
    {
        null => "nil", bool => "bool", string => "string", long or int => "int", double => "float64",
        IReadOnlyDictionary<string, string> => "map[string]string", IDictionary => "map[string]interface {}", long[] => "[]int", IList => "[]interface {}",
        Delegate => "func", _ => v.GetType().Name,
    };
    private static string GoNil(object? v) => v is null ? "<nil>" : TypeName(v);

    public static bool IsInt(object? v) => v is long or int or short or byte or sbyte or ushort or uint or ulong;
    public static bool IsNumber(object? v) => IsInt(v) || v is double or float or decimal;
    private static long L(object? v) => Convert.ToInt64(v, CultureInfo.InvariantCulture);

    public static double ToFloat(object? v) => IsNumber(v) ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : throw new RuleGoException($"invalid operation: float({GoNil(v)})");
    public static long ToInt(object? v) => IsInt(v) ? L(v) : IsNumber(v) ? (long)Convert.ToDouble(v, CultureInfo.InvariantCulture) : throw new RuleGoException($"invalid operation: int({GoNil(v)})");

    public static object Negate(object? v) => IsInt(v) ? -L(v) : IsNumber(v) ? -ToFloat(v) : throw new RuleGoException($"invalid operation: - {GoNil(v)}");

    public static object? Arith(object? a, object? b, string op)
    {
        if (IsInt(a) && IsInt(b))
        {
            long x = L(a), y = L(b);
            return op switch
            {
                "+" => unchecked(x + y), "-" => unchecked(x - y), "*" => unchecked(x * y),
                _ => y == 0 ? throw new RuleGoException("integer divide by zero") : x % y,
            };
        }
        if (op != "%" && IsNumber(a) && IsNumber(b))
        {
            double x = ToFloat(a), y = ToFloat(b);
            return op switch { "+" => x + y, "-" => x - y, _ => x * y };
        }
        if (op == "+" && a is string s && b is string t) return s + t;
        if (op is "+" or "-" && a is DateTimeOffset d && b is TimeSpan ts) return op == "+" ? d + ts : d - ts;
        if (op == "-" && a is DateTimeOffset d1 && b is DateTimeOffset d2) return d1 - d2;
        if (op is "+" or "-" && a is TimeSpan t1 && b is TimeSpan t2) return op == "+" ? t1 + t2 : t1 - t2;
        throw new RuleGoException($"invalid operation: {GoNil(a)} {op} {GoNil(b)}");
    }

    public static int Compare(object? a, object? b, string op)
    {
        if (IsInt(a) && IsInt(b)) return L(a).CompareTo(L(b));
        if (IsNumber(a) && IsNumber(b)) return ToFloat(a).CompareTo(ToFloat(b));
        if (a is string s && b is string t) return string.CompareOrdinal(s, t);
        if (a is DateTimeOffset d1 && b is DateTimeOffset d2) return d1.CompareTo(d2);
        if (a is TimeSpan t1 && b is TimeSpan t2) return t1.CompareTo(t2);
        throw new RuleGoException($"invalid operation: {GoNil(a)} {op} {GoNil(b)}");
    }

    public static bool Equal(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (IsInt(a) && IsInt(b)) return L(a) == L(b);
        if (IsNumber(a) && IsNumber(b)) return ToFloat(a) == ToFloat(b);
        if (a is string || b is string) return a is string s && b is string t && s == t;
        if (a is IDictionary x && b is IDictionary y)
        {
            if (x.Count != y.Count) return false;
            foreach (DictionaryEntry e in x) if (!y.Contains(e.Key) || !Equal(e.Value, y[e.Key])) return false;
            return true;
        }
        if (a is IList p && b is IList q)
        {
            if (p.Count != q.Count) return false;
            for (var i = 0; i < p.Count; i++) if (!Equal(p[i], q[i])) return false;
            return true;
        }
        return a.Equals(b);
    }

    public static long[] Range(object? a, object? b)
    {
        long lo = ToInt(a), hi = ToInt(b);
        if (hi < lo) return [];
        if (hi - lo + 1 > 1_000_000) throw new RuleGoException("memory budget exceeded");
        var r = new long[hi - lo + 1];
        for (var i = 0; i < r.Length; i++) r[i] = lo + i;
        return r;
    }

    public static bool In(object? needle, object? hay) => hay switch
    {
        null => false,
        IDictionary m => needle is string k ? m.Contains(k) : needle is null ? false : throw new RuleGoException($"cannot use {TypeName(needle)} as key"),
        IReadOnlyDictionary<string, string> m => needle is string k && m.ContainsKey(k),
        IList l => l.Cast<object?>().Any(x => Equal(x, needle)),
        _ => throw new RuleGoException($"operator \"in\" not defined on {TypeName(hay)}"),
    };

    public static object? Fetch(object? from, object? key)
    {
        switch (from)
        {
            case null: throw new RuleGoException($"cannot fetch {Str.ToString(key)} from <nil>");
            case IDictionary<string, object?> m: return key is string k ? m.TryGetValue(k, out var v) ? v : null : throw Bad(from, key);
            case IReadOnlyDictionary<string, string> m: return key is string k2 ? m.TryGetValue(k2, out var v2) ? v2 : "" : throw Bad(from, key);
            case IDictionary m: return key is not null && m.Contains(key) ? m[key] : null;
            case IList l:
                if (!IsNumber(key)) throw Bad(from, key);
                var i = ToInt(key);
                if (i < 0) i += l.Count;
                return i >= 0 && i < l.Count ? l[(int)i] : throw new RuleGoException($"index out of range: {Str.ToString(key)} (array length is {l.Count})");
            case string s:
                if (!IsNumber(key)) throw Bad(from, key);
                var j = ToInt(key);
                if (j < 0) j += s.Length;
                return j >= 0 && j < s.Length ? s[(int)j].ToString() : throw new RuleGoException($"index out of range: {Str.ToString(key)} (array length is {s.Length})");
            default:
                if (key is string name && !IsNumber(from) && from is not bool)
                {
                    var p = JsonProps.Of(from.GetType()).FirstOrDefault(x => x.Name == name || x.Info.Name == name);
                    if (p is not null) return p.Info.GetValue(from);
                }
                throw Bad(from, key);
        }
    }

    private static RuleGoException Bad(object from, object? key) => new($"cannot fetch {Str.ToString(key)} from {TypeName(from)}");

    public static object? Slice(object? v, object? from, object? to)
    {
        var len = v switch { string s => s.Length, IList l => l.Count, _ => throw new RuleGoException($"cannot slice {GoNil(v)}") };
        int Norm(object? x, int dflt)
        {
            if (x is null) return dflt;
            var i = ToInt(x);
            if (i < 0) i += len;
            return (int)Math.Clamp(i, 0, len);
        }
        int a = Norm(from, 0), b = Norm(to, len);
        if (a > b) a = b;
        return v switch
        {
            string s => s[a..b],
            long[] arr => arr[a..b],
            IList l => l.Cast<object?>().Skip(a).Take(b - a).ToList(),
            _ => null,
        };
    }

    public static object? Invoke(object? f, List<ExprProgram.Eval> args, ExprProgram.Scope s, string name)
    {
        if (f is not Delegate d) throw new RuleGoException(f is null ? $"reflect: call of nil function {name}" : $"{name} is not callable");
        var ps = d.Method.GetParameters();
        var argv = args.ConvertAll(a => a(s));
        // Static lambdas compiled with a closure argument expose the same parameter list through Invoke.
        ps = d.GetType().GetMethod("Invoke")!.GetParameters();
        var variadic = ps.Length == 1 && ps[0].ParameterType == typeof(object?[]);
        if (!variadic && ps.Length != argv.Count) throw new RuleGoException($"invalid number of arguments for {name}: expected {ps.Length}, got {argv.Count}");
        object?[] call = variadic ? [argv.ToArray()] : [.. argv.Select((v, i) => Maps.ConvertTo(v, ps[i].ParameterType))];
        try { return d.DynamicInvoke(call); }
        catch (System.Reflection.TargetInvocationException e) { throw e.InnerException as RuleGoException ?? new RuleGoException(e.InnerException!.Message, e.InnerException); }
    }

    public static object? InvokeMember(object? v, string name, List<ExprProgram.Eval> args, ExprProgram.Scope s)
    {
        if (v is DateTimeOffset or TimeSpan) return ExprBuiltins.TimeMethod(v, name, args.ConvertAll(a => a(s)));
        return Invoke(Fetch(v, name), args, s, name);
    }
}

internal static class ExprBuiltins
{
    public readonly record struct Builtin(int Min, int Max, string Result, Func<object?[], object?> Fn);

    public static readonly Dictionary<string, Builtin> Table = Build();

    private static string S(object? v, string fn) => v as string ?? throw new RuleGoException($"invalid argument for {fn} (type {ExprRuntime.TypeName(v)})");
    private static IList A(object? v, string fn) => v as IList ?? throw new RuleGoException($"cannot {fn} from {ExprRuntime.TypeName(v)}");
    private static int I(object? v) => (int)ExprRuntime.ToInt(v);

    private static Dictionary<string, Builtin> Build()
    {
        var t = new Dictionary<string, Builtin>();
        void Add(string n, int min, int max, Func<object?[], object?> f, string result = "") => t[n] = new(min, max, result, f);

        Add("len", 1, 1, a => a[0] switch
        {
            string s => (long)s.EnumerateRunes().Count(),
            ICollection c => (long)c.Count,
            IReadOnlyCollection<KeyValuePair<string, string>> c => (long)c.Count,
            _ => throw new RuleGoException($"invalid argument for len (type {ExprRuntime.TypeName(a[0])})"),
        }, "int");
        Add("type", 1, 1, a => a[0] switch
        {
            null => "nil", bool => "bool", string => "string", double or float => "float", IDictionary or IReadOnlyDictionary<string, string> => "map",
            IList => "array", Delegate => "func", _ when ExprRuntime.IsInt(a[0]) => "int", _ => a[0]!.GetType().Name,
        }, "string");
        Add("abs", 1, 1, a => ExprRuntime.IsInt(a[0]) ? Math.Abs(ExprRuntime.ToInt(a[0])) : Math.Abs(Num(a[0], "abs")));
        Add("ceil", 1, 1, a => Math.Ceiling(Num(a[0], "ceil")), "float64");
        Add("floor", 1, 1, a => Math.Floor(Num(a[0], "floor")), "float64");
        Add("round", 1, 1, a => Math.Round(Num(a[0], "round"), MidpointRounding.AwayFromZero), "float64");
        Add("int", 1, 1, a => a[0] switch
        {
            string s => long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l : throw new RuleGoException($"invalid operation: int({s})"),
            TimeSpan d => d.Ticks * 100,
            _ => ExprRuntime.ToInt(a[0]),
        }, "int");
        Add("float", 1, 1, a => a[0] is string s
            ? double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : throw new RuleGoException($"invalid operation: float({s})")
            : ExprRuntime.ToFloat(a[0]), "float64");
        Add("string", 1, 1, a => GoFormat.V(a[0]), "string");
        Add("trim", 1, 2, a => a.Length == 1 ? S(a[0], "trim").Trim() : S(a[0], "trim").Trim(S(a[1], "trim").ToCharArray()), "string");
        Add("trimPrefix", 1, 2, a => { var (s, p) = (S(a[0], "trimPrefix"), a.Length > 1 ? S(a[1], "trimPrefix") : " "); return s.StartsWith(p, StringComparison.Ordinal) ? s[p.Length..] : s; }, "string");
        Add("trimSuffix", 1, 2, a => { var (s, p) = (S(a[0], "trimSuffix"), a.Length > 1 ? S(a[1], "trimSuffix") : " "); return s.EndsWith(p, StringComparison.Ordinal) ? s[..^p.Length] : s; }, "string");
        Add("upper", 1, 1, a => S(a[0], "upper").ToUpperInvariant(), "string");
        Add("lower", 1, 1, a => S(a[0], "lower").ToLowerInvariant(), "string");
        Add("split", 2, 3, a => Split(S(a[0], "split"), S(a[1], "split"), a.Length > 2 ? I(a[2]) : -1, false));
        Add("splitAfter", 2, 3, a => Split(S(a[0], "splitAfter"), S(a[1], "splitAfter"), a.Length > 2 ? I(a[2]) : -1, true));
        Add("replace", 3, 4, a =>
        {
            var (s, o, n, c) = (S(a[0], "replace"), S(a[1], "replace"), S(a[2], "replace"), a.Length > 3 ? I(a[3]) : -1);
            if (c < 0) return o.Length == 0 ? s : s.Replace(o, n, StringComparison.Ordinal);
            var pos = 0;
            while (c-- > 0 && o.Length > 0 && (pos = s.IndexOf(o, pos, StringComparison.Ordinal)) >= 0) { s = s[..pos] + n + s[(pos + o.Length)..]; pos += n.Length; }
            return s;
        }, "string");
        Add("repeat", 2, 2, a => I(a[1]) is >= 0 and <= 1_000_000 and var n ? new StringBuilder().Insert(0, S(a[0], "repeat"), n).ToString() : throw new RuleGoException("memory budget exceeded"), "string");
        Add("join", 1, 2, a => string.Join(a.Length > 1 ? S(a[1], "join") : "", A(a[0], "join").Cast<object?>().Select(x => S(x, "join"))), "string");
        Add("indexOf", 2, 2, a => (long)S(a[0], "indexOf").IndexOf(S(a[1], "indexOf"), StringComparison.Ordinal), "int");
        Add("lastIndexOf", 2, 2, a => (long)S(a[0], "lastIndexOf").LastIndexOf(S(a[1], "lastIndexOf"), StringComparison.Ordinal), "int");
        Add("hasPrefix", 2, 2, a => S(a[0], "hasPrefix").StartsWith(S(a[1], "hasPrefix"), StringComparison.Ordinal), "bool");
        Add("hasSuffix", 2, 2, a => S(a[0], "hasSuffix").EndsWith(S(a[1], "hasSuffix"), StringComparison.Ordinal), "bool");
        Add("max", 1, int.MaxValue, a => Flat(a).Aggregate((x, y) => ExprRuntime.Compare(x, y, ">") >= 0 ? x : y));
        Add("min", 1, int.MaxValue, a => Flat(a).Aggregate((x, y) => ExprRuntime.Compare(x, y, "<") <= 0 ? x : y));
        Add("mean", 1, int.MaxValue, a => Flat(a).DefaultIfEmpty(0.0).Average(ExprRuntime.ToFloat), "float64");
        Add("median", 1, int.MaxValue, a =>
        {
            var v = Flat(a).Select(ExprRuntime.ToFloat).Order().ToArray();
            return v.Length == 0 ? 0.0 : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
        }, "float64");
        Add("toJSON", 1, 1, a => GoJson.Serialize(a[0], true).Replace("<", "\\u003c").Replace(">", "\\u003e").Replace("&", "\\u0026"), "string");
        Add("fromJSON", 1, 1, a => GoJson.Parse(S(a[0], "fromJSON")));
        Add("toBase64", 1, 1, a => Convert.ToBase64String(Encoding.UTF8.GetBytes(S(a[0], "toBase64"))), "string");
        Add("fromBase64", 1, 1, a =>
        {
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(S(a[0], "fromBase64"))); }
            catch (FormatException) { throw new RuleGoException("illegal base64 data at input byte 0"); }
        }, "string");
        Add("now", 0, 1, a => a.Length == 1 && a[0] is TimeZoneInfo z ? TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, z) : DateTimeOffset.Now);
        Add("duration", 1, 1, a => GoTime.ParseDuration(S(a[0], "duration")));
        Add("date", 1, 3, a => DateTimeOffset.TryParse(S(a[0], "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : throw new RuleGoException($"invalid date {a[0]}"));
        Add("timezone", 1, 1, a => TimeZoneInfo.FindSystemTimeZoneById(S(a[0], "timezone")));
        Add("first", 1, 1, a => a[0] is IList { Count: > 0 } l ? l[0] : null);
        Add("last", 1, 1, a => a[0] is IList { Count: > 0 } l ? l[^1] : null);
        Add("get", 2, 2, a =>
        {
            try { return a[0] is null ? null : ExprRuntime.Fetch(a[0], a[1]); } catch (RuleGoException) { return null; }
        });
        Add("take", 2, 2, a => A(a[0], "take").Cast<object?>().Take(I(a[1])).ToList());
        Add("keys", 1, 1, a => a[0] switch
        {
            IDictionary m => m.Keys.Cast<object?>().ToList(),
            IReadOnlyDictionary<string, string> m => m.Keys.Cast<object?>().ToList(),
            _ => throw new RuleGoException($"cannot get keys from {ExprRuntime.TypeName(a[0])}"),
        });
        Add("values", 1, 1, a => a[0] switch
        {
            IDictionary m => m.Values.Cast<object?>().ToList(),
            IReadOnlyDictionary<string, string> m => m.Values.Cast<object?>().ToList(),
            _ => throw new RuleGoException($"cannot get values from {ExprRuntime.TypeName(a[0])}"),
        });
        Add("toPairs", 1, 1, a => a[0] is IDictionary m
            ? m.Keys.Cast<object>().Select(k => (object?)new List<object?> { k, m[k] }).ToList()
            : throw new RuleGoException($"cannot transform {ExprRuntime.TypeName(a[0])} to pairs"));
        Add("fromPairs", 1, 1, a => A(a[0], "fromPairs").Cast<IList>().ToDictionary(p => Str.ToString(p[0]), p => p[1]));
        Add("reverse", 1, 1, a => A(a[0], "reverse").Cast<object?>().Reverse().ToList());
        Add("uniq", 1, 1, a =>
        {
            var r = new List<object?>();
            foreach (var x in A(a[0], "uniq")) if (!r.Any(y => ExprRuntime.Equal(x, y))) r.Add(x);
            return r;
        });
        Add("concat", 1, int.MaxValue, a => a.SelectMany(x => A(x, "concat").Cast<object?>()).ToList());
        Add("flatten", 1, 1, a => Flatten(A(a[0], "flatten")).ToList());
        Add("sort", 1, 2, a => Sort(A(a[0], "sort").Cast<object?>().Select(x => (x, x)), a.Length > 1 ? S(a[1], "sort") : "asc"));
        foreach (var (n, f) in new (string, Func<long, long, long>)[]
                 { ("bitand", (x, y) => x & y), ("bitor", (x, y) => x | y), ("bitxor", (x, y) => x ^ y), ("bitnand", (x, y) => x & ~y),
                   ("bitshl", (x, y) => x << (int)y), ("bitshr", (x, y) => x >> (int)y), ("bitushr", (x, y) => x >>> (int)y) })
            Add(n, 2, 2, a => f(ExprRuntime.ToInt(a[0]), ExprRuntime.ToInt(a[1])), "int");
        Add("bitnot", 1, 1, a => ~ExprRuntime.ToInt(a[0]), "int");
        return t;
    }

    private static double Num(object? v, string fn) => ExprRuntime.IsNumber(v) ? ExprRuntime.ToFloat(v) : throw new RuleGoException($"invalid argument for {fn} (type {ExprRuntime.TypeName(v)})");
    private static IEnumerable<object?> Flat(IEnumerable<object?> a) => a.SelectMany(x => x is IList l ? Flat(l.Cast<object?>()) : [x]);
    private static IEnumerable<object?> Flatten(IList l) => l.Cast<object?>().SelectMany(x => x is IList i ? Flatten(i) : [x]);

    private static List<object?> Split(string s, string sep, int n, bool after)
    {
        var parts = sep.Length == 0 ? [.. s.EnumerateRunes().Select(r => r.ToString())] : n > 0 ? s.Split(sep, n) : s.Split(sep);
        return [.. parts.Select((p, i) => (object?)(after && i < parts.Length - 1 ? p + sep : p))];
    }

    private static List<object?> Sort(IEnumerable<(object? Key, object? Value)> items, string order)
    {
        if (order is not ("asc" or "desc")) throw new RuleGoException($"invalid order {order}, expected asc or desc");
        var cmp = Comparer<object?>.Create((x, y) => ExprRuntime.Compare(x, y, "<"));
        return [.. (order == "desc" ? items.OrderByDescending(p => p.Key, cmp) : items.OrderBy(p => p.Key, cmp)).Select(p => p.Value)];
    }

    public static ExprProgram.Eval Predicate(string name, List<ExprProgram.Eval> args)
    {
        return s =>
        {
            var list = args[0](s) as IList ?? throw new RuleGoException($"builtin {name} takes only array");
            var scope = s.Predicate();
            object? P(int i) { scope.Index = i; scope.Item = list[i]; return args[1](scope); }
            bool B(int i) => P(i) is bool b ? b : throw new RuleGoException("predicate should return boolean");
            var n = list.Count;
            switch (name)
            {
                case "all": for (var i = 0; i < n; i++) if (!B(i)) return false; return true;
                case "none": for (var i = 0; i < n; i++) if (B(i)) return false; return true;
                case "any": for (var i = 0; i < n; i++) if (B(i)) return true; return false;
                case "one": { var c = 0; for (var i = 0; i < n; i++) if (B(i)) c++; return c == 1; }
                case "count":
                    { var c = 0L; for (var i = 0; i < n; i++) if (args.Count > 1 ? B(i) : list[i] is true) c++; return c; }
                case "filter": { var r = new List<object?>(); for (var i = 0; i < n; i++) if (B(i)) r.Add(list[i]); return r; }
                case "map": { var r = new List<object?>(n); for (var i = 0; i < n; i++) r.Add(P(i)); return r; }
                case "find": for (var i = 0; i < n; i++) if (B(i)) return list[i]; return null;
                case "findIndex": for (var i = 0; i < n; i++) if (B(i)) return (long)i; return null;
                case "findLast": for (var i = n - 1; i >= 0; i--) if (B(i)) return list[i]; return null;
                case "findLastIndex": for (var i = n - 1; i >= 0; i--) if (B(i)) return (long)i; return null;
                case "sum":
                    { object? sum = 0L; for (var i = 0; i < n; i++) sum = ExprRuntime.Arith(sum, args.Count > 1 ? P(i) : list[i], "+"); return sum; }
                case "groupBy":
                    {
                        var g = new Dict();
                        for (var i = 0; i < n; i++)
                        {
                            var k = Str.ToString(P(i));
                            if (!g.TryGetValue(k, out var bucket)) g[k] = bucket = new List<object?>();
                            ((List<object?>)bucket!).Add(list[i]);
                        }
                        return g;
                    }
                case "sortBy":
                    { var items = new List<(object?, object?)>(n); for (var i = 0; i < n; i++) items.Add((P(i), list[i])); return Sort(items, args.Count > 2 ? (string)args[2](s)! : "asc"); }
                default: // reduce
                    {
                        var start = 0;
                        if (args.Count > 2) scope.Acc = args[2](s);
                        else { if (n == 0) throw new RuleGoException("reduce of empty array with no initial value"); scope.Acc = list[0]; start = 1; }
                        for (var i = start; i < n; i++) scope.Acc = P(i);
                        return scope.Acc;
                    }
            }
        };
    }

    public static object? TimeMethod(object target, string name, List<object?> args) => (target, name) switch
    {
        (DateTimeOffset t, "Unix") => t.ToUnixTimeSeconds(),
        (DateTimeOffset t, "UnixMilli") => t.ToUnixTimeMilliseconds(),
        (DateTimeOffset t, "Year") => (long)t.Year,
        (DateTimeOffset t, "Month") => (long)t.Month,
        (DateTimeOffset t, "Day") => (long)t.Day,
        (DateTimeOffset t, "Hour") => (long)t.Hour,
        (DateTimeOffset t, "Minute") => (long)t.Minute,
        (DateTimeOffset t, "Second") => (long)t.Second,
        (DateTimeOffset t, "Weekday") => (long)t.DayOfWeek,
        (DateTimeOffset t, "UTC") => t.ToUniversalTime(),
        (DateTimeOffset t, "Add") => t + (TimeSpan)args[0]!,
        (DateTimeOffset t, "Sub") => t - (DateTimeOffset)args[0]!,
        (DateTimeOffset t, "Before") => t < (DateTimeOffset)args[0]!,
        (DateTimeOffset t, "After") => t > (DateTimeOffset)args[0]!,
        (DateTimeOffset t, "Format") => GoFormat.Time(t, (string)args[0]!),
        (TimeSpan d, "Seconds") => d.TotalSeconds,
        (TimeSpan d, "Minutes") => d.TotalMinutes,
        (TimeSpan d, "Hours") => d.TotalHours,
        (TimeSpan d, "Milliseconds") => (long)d.TotalMilliseconds,
        (TimeSpan d, "String") => Str.GoDuration(d),
        _ => throw new RuleGoException($"cannot call {name} on {target.GetType().Name}"),
    };
}

/// <summary>Go fmt verbs and time layouts used by expressions and templates.</summary>
internal static class GoFormat
{
    /// <summary>fmt.Sprint / %v.</summary>
    public static string V(object? v)
    {
        switch (v)
        {
            case null: return "<nil>";
            case double d: return G(d);
            case float f: return G(f);
            case IReadOnlyDictionary<string, string> sm: return "map[" + string.Join(' ', sm.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{p.Value}")) + "]";
            case IDictionary m: return "map[" + string.Join(' ', m.Keys.Cast<object>().Select(k => k.ToString()!).Order(StringComparer.Ordinal).Select(k => $"{k}:{V(m[k])}")) + "]";
            case byte[] b: return "[" + string.Join(' ', b) + "]";
            case IList l: return "[" + string.Join(' ', l.Cast<object?>().Select(V)) + "]";
            default: return Str.ToString(v);
        }
    }

    /// <summary>%v for floats: shortest %g with exponent threshold 21.</summary>
    private static string G(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return GoJson.FormatPlain(d);
        var abs = Math.Abs(d);
        if (abs == 0 || (abs >= 1e-4 && abs < 1e21)) return GoJson.FormatPlain(d);
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        var e = s.IndexOf('E');
        if (e < 0) { s = d.ToString("E16", CultureInfo.InvariantCulture); e = s.IndexOf('E'); s = s[..e].TrimEnd('0').TrimEnd('.') + s[e..]; e = s.IndexOf('E'); }
        var exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
        return $"{s[..e]}e{(exp < 0 ? '-' : '+')}{Math.Abs(exp):00}";
    }

    public static string Time(DateTimeOffset t, string layout)
    {
        (string Go, string Net)[] map =
        [
            ("2006", "yyyy"), ("January", "MMMM"), ("Jan", "MMM"), ("01", "MM"), ("Monday", "dddd"), ("Mon", "ddd"), ("02", "dd"), ("15", "HH"),
            ("03", "hh"), ("04", "mm"), ("05", "ss"), (".000000", ".ffffff"), (".000", ".fff"), ("PM", "tt"), ("Z07:00", "zzz"), ("-07:00", "zzz"),
        ];
        var sb = new StringBuilder();
        for (var i = 0; i < layout.Length;)
        {
            var hit = Array.Find(map, m => layout.AsSpan(i).StartsWith(m.Go, StringComparison.Ordinal));
            if (hit.Go is null) { sb.Append(layout[i++]); continue; }
            sb.Append(hit.Go == "Z07:00" && t.Offset == TimeSpan.Zero ? "Z" : t.ToString(hit.Net.Length == 1 ? "%" + hit.Net : hit.Net, CultureInfo.InvariantCulture));
            i += hit.Go.Length;
        }
        return sb.ToString();
    }
}
