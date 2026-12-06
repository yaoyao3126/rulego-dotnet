using System.Collections;
namespace RuleGo.Utils;

/// <summary>Interpreter for the commonly used subset of Go's text/template: pipelines, if/else, range, with, variables, define/template, comments, trim markers.</summary>
public sealed class GoTemplate
{
    private abstract record Node;
    private sealed record Text(string Value) : Node;
    private sealed record Action(Pipe Pipe) : Node;
    private sealed record If(Pipe Cond, List<Node> Then, List<Node>? Else, bool With) : Node;
    private sealed record Range(Pipe Over, List<Node> Body, List<Node>? Else) : Node;
    private sealed record Include(string Name, Pipe? Arg) : Node;
    private sealed record Loop(bool Break) : Node;
    private sealed record Pipe(string[] Vars, bool Declare, List<List<Operand>> Commands);
    private sealed record Operand(string Kind, string Text, object? Value = null, Pipe? Sub = null, List<string>? Fields = null);

    private sealed class LoopSignal(bool isBreak) : Exception { public bool IsBreak => isBreak; }

    private sealed class Scope(Scope? parent)
    {
        private readonly Dictionary<string, object?> _vars = [];
        public void Declare(string n, object? v) => _vars[n] = v;
        public void Assign(string n, object? v) { for (var s = this; s is not null; s = s.Parent) if (s._vars.ContainsKey(n)) { s._vars[n] = v; return; } throw new RuleGoException($"undefined variable \"{n}\""); }
        public object? Get(string n) { for (var s = this; s is not null; s = s.Parent) if (s._vars.TryGetValue(n, out var v)) return v; throw new RuleGoException($"undefined variable \"{n}\""); }
        public Scope? Parent => parent;
    }

    private readonly List<Node> _root;
    private readonly Dictionary<string, List<Node>> _defines = [];
    private readonly Dictionary<string, object> _funcs;

    private GoTemplate(string src, Dictionary<string, object> funcs)
    {
        _funcs = funcs;
        var toks = Lex(src);
        var i = 0;
        _root = ParseList(toks, ref i, out var end);
        if (end.Length > 0) throw new RuleGoException($"template: unexpected {{{{{end}}}}}");
    }

    public static GoTemplate Parse(string src, Dictionary<string, object> funcs) => new(src, funcs);

    private static List<(bool IsAction, string Text)> Lex(string src)
    {
        var r = new List<(bool, string)>();
        var pos = 0;
        var trimNext = false;
        while (true)
        {
            var open = src.IndexOf("{{", pos, StringComparison.Ordinal);
            var text = open < 0 ? src[pos..] : src[pos..open];
            if (trimNext) text = text.TrimStart(' ', '\t', '\r', '\n');
            if (open < 0) { if (text.Length > 0) r.Add((false, text)); return r; }
            var start = open + 2;
            if (start + 1 < src.Length && src[start] == '-' && char.IsWhiteSpace(src[start + 1])) { text = text.TrimEnd(' ', '\t', '\r', '\n'); start++; }
            if (text.Length > 0) r.Add((false, text));
            var close = start;
            for (char q = '\0'; ; close++)
            {
                if (close + 1 >= src.Length) throw new RuleGoException("template: unclosed action");
                var c = src[close];
                if (q != '\0') { if (c == '\\' && q != '`') close++; else if (c == q) q = '\0'; }
                else if (c is '"' or '`' or '\'') q = c;
                else if (c == '}' && src[close + 1] == '}') break;
            }
            var body = src[start..close];
            trimNext = body.EndsWith(" -", StringComparison.Ordinal) || body.EndsWith("\n-", StringComparison.Ordinal);
            if (trimNext) body = body[..^1];
            body = body.Trim();
            if (!body.StartsWith("/*", StringComparison.Ordinal)) r.Add((true, body));
            pos = close + 2;
        }
    }

    private List<Node> ParseList(List<(bool IsAction, string Text)> toks, ref int i, out string end)
    {
        var list = new List<Node>();
        while (i < toks.Count)
        {
            var (isAction, text) = toks[i++];
            if (!isAction) { list.Add(new Text(text)); continue; }
            var word = text.Split([' ', '\t', '\n', '('], 2)[0];
            var rest = text[word.Length..].Trim();
            switch (word)
            {
                case "end": end = "end"; return list;
                case "else": end = text; return list;
                case "if" or "with": list.Add(ParseBranch(toks, ref i, rest, word == "with")); break;
                case "range":
                    {
                        var body = ParseList(toks, ref i, out var e);
                        list.Add(new Range(new PipeParser(rest).Parse(), body, e.StartsWith("else", StringComparison.Ordinal) ? ParseList(toks, ref i, out _) : null));
                        break;
                    }
                case "define" or "block":
                    {
                        var p = new PipeParser(rest);
                        var name = p.ReadString();
                        _defines[name] = ParseList(toks, ref i, out _);
                        if (word == "block") list.Add(new Include(name, p.Parse()));
                        break;
                    }
                case "template":
                    {
                        var p = new PipeParser(rest);
                        var name = p.ReadString();
                        list.Add(new Include(name, p.AtEnd ? null : p.Parse()));
                        break;
                    }
                case "break" when rest.Length == 0: list.Add(new Loop(true)); break;
                case "continue" when rest.Length == 0: list.Add(new Loop(false)); break;
                default:
                    var pipe = new PipeParser(text).Parse();
                    Check(pipe);
                    list.Add(new Action(pipe));
                    break;
            }
        }
        end = "";
        return list;
    }

    private void Check(Pipe p)
    {
        foreach (var o in p.Commands.SelectMany(c => c))
        {
            if (o.Kind == "ident" && !_funcs.ContainsKey(o.Text) && !Builtin.Contains(o.Text)) throw new RuleGoException($"template: function \"{o.Text}\" not defined");
            if (o.Sub is not null) Check(o.Sub);
        }
    }

    private static readonly HashSet<string> Builtin = ["and", "or", "not", "len", "index", "slice", "print", "printf", "println", "html", "js", "urlquery", "eq", "ne", "lt", "le", "gt", "ge", "call"];

    private If ParseBranch(List<(bool, string)> toks, ref int i, string cond, bool with)
    {
        var pipe = new PipeParser(cond).Parse();
        Check(pipe);
        var then = ParseList(toks, ref i, out var end);
        if (end.Length == 0) throw new RuleGoException("template: unexpected EOF");
        List<Node>? other = null;
        if (end.StartsWith("else", StringComparison.Ordinal))
        {
            var rest = end["else".Length..].Trim();
            other = rest.StartsWith("if", StringComparison.Ordinal) ? [ParseBranch(toks, ref i, rest[2..].Trim(), false)]
                : rest.StartsWith("with", StringComparison.Ordinal) ? [ParseBranch(toks, ref i, rest[4..].Trim(), true)] : ParseList(toks, ref i, out _);
        }
        return new(pipe, then, other, with);
    }

    private sealed class PipeParser(string s)
    {
        private int _i;
        public bool AtEnd { get { Skip(); return _i >= s.Length; } }
        private void Skip() { while (_i < s.Length && char.IsWhiteSpace(s[_i])) _i++; }

        public string ReadString() => ReadOperand().Value as string ?? throw new RuleGoException("template: missing name");

        public Pipe Parse(bool nested = false)
        {
            List<string> vars = [];
            var declare = false;
            Skip();
            var save = _i;
            while (_i < s.Length && s[_i] == '$')
            {
                var st = _i++;
                while (_i < s.Length && (char.IsLetterOrDigit(s[_i]) || s[_i] == '_')) _i++;
                vars.Add(s[st.._i]);
                Skip();
                if (_i < s.Length && s[_i] == ',') { _i++; Skip(); continue; }
                break;
            }
            if (vars.Count > 0 && s.AsSpan(_i).StartsWith(":=")) { declare = true; _i += 2; }
            else if (vars.Count > 0 && _i < s.Length && s[_i] == '=') _i++;
            else { vars.Clear(); _i = save; }
            var commands = new List<List<Operand>>();
            var cur = new List<Operand>();
            while (true)
            {
                Skip();
                if (_i >= s.Length || (nested && s[_i] == ')')) break;
                if (s[_i] == '|') { _i++; commands.Add(cur); cur = []; continue; }
                cur.Add(ReadOperand());
            }
            if (cur.Count == 0) throw new RuleGoException("template: missing value for command");
            commands.Add(cur);
            return new([.. vars], declare, commands);
        }

        private Operand ReadOperand()
        {
            Skip();
            var c = s[_i];
            if (c == '(')
            {
                _i++;
                var p = Parse(true);
                if (_i >= s.Length) throw new RuleGoException("template: unclosed left paren");
                _i++;
                return new("pipe", "", Sub: p, Fields: Fields());
            }
            if (c == '"')
            {
                var st = _i++;
                while (_i < s.Length && s[_i] != '"') _i += s[_i] == '\\' ? 2 : 1;
                if (_i >= s.Length) throw new RuleGoException("template: unterminated quoted string");
                return new("const", "", GoJson.Parse(s[st..++_i]));
            }
            if (c == '`') { var e = s.IndexOf('`', _i + 1); var v = s[(_i + 1)..e]; _i = e + 1; return new("const", "", v); }
            if (c == '.') return new("field", "", Fields: Fields());
            if (c == '$')
            {
                var st = _i++;
                while (_i < s.Length && (char.IsLetterOrDigit(s[_i]) || s[_i] == '_')) _i++;
                return new("var", s[st.._i], Fields: Fields());
            }
            var start = _i;
            while (_i < s.Length && !char.IsWhiteSpace(s[_i]) && s[_i] is not (')' or '|' or '(')) _i++;
            if (_i == start) throw new RuleGoException($"template: unexpected \"{c}\" in command");
            var w = s[start.._i];
            if (w is "true" or "false") return new("const", w, w == "true");
            if (w == "nil") return new("const", w);
            if (long.TryParse(w, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return new("const", w, l);
            if (double.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return new("const", w, d);
            return char.IsLetter(w[0]) || w[0] == '_' ? new("ident", w) : throw new RuleGoException($"template: unexpected \"{w}\" in command");
        }

        private List<string> Fields()
        {
            var r = new List<string>();
            while (_i < s.Length && s[_i] == '.')
            {
                var st = ++_i;
                while (_i < s.Length && (char.IsLetterOrDigit(s[_i]) || s[_i] == '_')) _i++;
                if (_i > st) r.Add(s[st.._i]); else break;
            }
            return r;
        }
    }

    public string Execute(object? data)
    {
        var sb = new StringBuilder();
        var scope = new Scope(null);
        scope.Declare("$", data);
        Run(_root, data, scope, sb);
        return sb.ToString();
    }

    private void Run(List<Node> nodes, object? dot, Scope scope, StringBuilder sb)
    {
        foreach (var n in nodes)
            switch (n)
            {
                case Text t: sb.Append(t.Value); break;
                case Action a:
                    var v = Eval(a.Pipe, dot, scope);
                    if (a.Pipe.Vars.Length == 0) sb.Append(v is null ? "<no value>" : GoFormat.V(v));
                    break;
                case If f:
                    {
                        var inner = new Scope(scope);
                        var c = Eval(f.Cond, dot, inner);
                        if (Truth(c)) Run(f.Then, f.With ? c : dot, inner, sb);
                        else if (f.Else is not null) Run(f.Else, dot, inner, sb);
                        break;
                    }
                case Range r: RunRange(r, dot, scope, sb); break;
                case Include inc:
                    {
                        var body = _defines.GetValueOrDefault(inc.Name) ?? throw new RuleGoException($"template \"{inc.Name}\" not defined");
                        var arg = inc.Arg is null ? null : Eval(inc.Arg, dot, scope);
                        var s = new Scope(null);
                        s.Declare("$", arg);
                        Run(body, arg, s, sb);
                        break;
                    }
                case Loop l: throw new LoopSignal(l.Break);
            }
    }

    private void RunRange(Range r, object? dot, Scope scope, StringBuilder sb)
    {
        var over = Eval(r.Over with { Vars = [] }, dot, scope);
        IEnumerable<(object? Key, object? Value)> items = over switch
        {
            null => [],
            IDictionary m => m.Keys.Cast<object>().OrderBy(k => k.ToString(), StringComparer.Ordinal).Select(k => ((object?)k, m[k])),
            IReadOnlyDictionary<string, string> m => m.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => ((object?)p.Key, (object?)p.Value)),
            IList l => l.Cast<object?>().Select((x, i) => ((object?)(long)i, x)),
            long n => Enumerable.Range(0, (int)Math.Max(0, n)).Select(x => ((object?)(long)x, (object?)(long)x)),
            _ => throw new RuleGoException($"range can't iterate over {GoFormat.V(over)}"),
        };
        var any = false;
        foreach (var (k, v) in items)
        {
            any = true;
            var inner = new Scope(scope);
            if (r.Over.Vars is [var only]) inner.Declare(only, v);
            else if (r.Over.Vars is [var kn, var vn]) { inner.Declare(kn, k); inner.Declare(vn, v); }
            try { Run(r.Body, v, inner, sb); }
            catch (LoopSignal s) { if (s.IsBreak) break; }
        }
        if (!any && r.Else is not null) Run(r.Else, dot, scope, sb);
    }

    private static bool Truth(object? v) => v switch
    {
        null => false, bool b => b, string s => s.Length > 0, ICollection c => c.Count > 0,
        IReadOnlyCollection<KeyValuePair<string, string>> c => c.Count > 0,
        _ => !ExprRuntime.IsNumber(v) || ExprRuntime.ToFloat(v) != 0,
    };

    private object? Eval(Pipe p, object? dot, Scope scope)
    {
        object? v = null;
        var first = true;
        foreach (var cmd in p.Commands) { v = Command(cmd, dot, scope, first ? null : [v]); first = false; }
        foreach (var name in p.Vars) { if (p.Declare) scope.Declare(name, v); else scope.Assign(name, v); }
        return v;
    }

    private object? Value(Operand o, object? dot, Scope scope)
    {
        var v = o.Kind switch
        {
            "const" => o.Value,
            "field" => dot,
            "var" => scope.Get(o.Text),
            "pipe" => Eval(o.Sub!, dot, scope),
            _ => Call(o.Text, []),
        };
        foreach (var f in o.Fields ?? [])
        {
            // Missing map keys yield no value; a field of no value stays no value.
            if (v is null) return null;
            try { v = ExprRuntime.Fetch(v, f); }
            catch (RuleGoException) { throw new RuleGoException($"template: can't evaluate field {f} in type {ExprRuntime.TypeName(v)}"); }
        }
        return v;
    }

    private object? Command(List<Operand> cmd, object? dot, Scope scope, object?[]? piped)
    {
        if (cmd[0].Kind == "ident")
        {
            if (cmd[0].Text is "and" or "or")
            {
                object? v = null;
                foreach (var o in cmd.Skip(1)) { v = Value(o, dot, scope); if (Truth(v) == (cmd[0].Text == "or")) return v; }
                return piped is null ? v : piped[0];
            }
            return Call(cmd[0].Text, [.. cmd.Skip(1).Select(o => Value(o, dot, scope)), .. piped ?? []]);
        }
        if (cmd.Count > 1 || piped is not null) throw new RuleGoException("template: can't give argument to non-function");
        return Value(cmd[0], dot, scope);
    }

    private object? Call(string name, object?[] a)
    {
        if (_funcs.TryGetValue(name, out var f) && f is Delegate d)
        {
            var ps = d.GetType().GetMethod("Invoke")!.GetParameters();
            if (ps.Length != a.Length) throw new RuleGoException($"wrong number of args for {name}: want {ps.Length} got {a.Length}");
            try { return d.DynamicInvoke([.. a.Select((x, i) => Maps.ConvertTo(x, ps[i].ParameterType))]); }
            catch (System.Reflection.TargetInvocationException e) { throw new RuleGoException($"error calling {name}: {e.InnerException!.Message}", e); }
        }
        try
        {
            return name switch
            {
                "not" => !Truth(a[0]),
                "len" => ExprBuiltins.Table["len"].Fn(a),
                "index" => a.Skip(1).Aggregate(a[0], (x, k) => ExprRuntime.Fetch(x, k)),
                "slice" => ExprRuntime.Slice(a[0], a.ElementAtOrDefault(1), a.ElementAtOrDefault(2)),
                "print" => string.Concat(a.Select(GoFormat.V)),
                "println" => string.Join(' ', a.Select(GoFormat.V)) + "\n",
                "printf" => Printf((string)a[0]!, a[1..]),
                "html" => System.Net.WebUtility.HtmlEncode(GoFormat.V(a[0])),
                "js" => System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(GoFormat.V(a[0])),
                "urlquery" => System.Net.WebUtility.UrlEncode(GoFormat.V(a[0])),
                "eq" => a.Skip(1).Any(x => ExprRuntime.Equal(a[0], x)),
                "ne" => !ExprRuntime.Equal(a[0], a[1]),
                "lt" => ExprRuntime.Compare(a[0], a[1], "<") < 0,
                "le" => ExprRuntime.Compare(a[0], a[1], "<=") <= 0,
                "gt" => ExprRuntime.Compare(a[0], a[1], ">") > 0,
                "ge" => ExprRuntime.Compare(a[0], a[1], ">=") >= 0,
                _ => throw new RuleGoException($"template: function \"{name}\" not defined"),
            };
        }
        catch (IndexOutOfRangeException) { throw new RuleGoException($"wrong number of args for {name}"); }
    }

    private static string Printf(string fmt, object?[] args)
    {
        var sb = new StringBuilder();
        var n = 0;
        for (var i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%') { sb.Append(fmt[i]); continue; }
            if (++i >= fmt.Length) { sb.Append("%!(NOVERB)"); break; }
            if (fmt[i] == '%') { sb.Append('%'); continue; }
            var st = i;
            while (i < fmt.Length && "+-# 0123456789.".Contains(fmt[i])) i++;
            var flags = fmt[st..i];
            if (n >= args.Length) { sb.Append($"%!{fmt[i]}(MISSING)"); continue; }
            var v = args[n++];
            var dot = flags.IndexOf('.');
            var prec = dot >= 0 && int.TryParse(flags[(dot + 1)..], out var pr) ? pr : -1;
            var text = fmt[i] switch
            {
                's' or 'v' => GoFormat.V(v),
                'd' => ExprRuntime.ToInt(v).ToString(CultureInfo.InvariantCulture),
                'f' => ExprRuntime.ToFloat(v).ToString("F" + (prec < 0 ? 6 : prec), CultureInfo.InvariantCulture),
                'q' => GoJson.Serialize(GoFormat.V(v)),
                'x' => v is string s ? Convert.ToHexStringLower(Encoding.UTF8.GetBytes(s)) : ExprRuntime.ToInt(v).ToString("x"),
                't' => GoFormat.V(v),
                var c => $"%!{c}({GoFormat.V(v)})",
            };
            var widthText = (dot >= 0 ? flags[..dot] : flags).TrimStart('+', '-', '#', ' ', '0');
            if (int.TryParse(widthText, out var w)) text = flags.Contains('-') ? text.PadRight(w) : text.PadLeft(w, flags.StartsWith('0') && fmt[i] is 'd' or 'f' or 'x' ? '0' : ' ');
            sb.Append(text);
        }
        return sb.ToString();
    }
}
