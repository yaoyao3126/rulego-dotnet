namespace RuleGo.Utils;

/// <summary>A parsed Go text/template: the body, and the templates it defines.</summary>
internal sealed record TemplateTree(List<TemplateNode> Root, Dictionary<string, List<TemplateNode>> Defines);

internal abstract record TemplateNode;
internal sealed record TextNode(string Value) : TemplateNode;
internal sealed record ActionNode(Pipe Pipe) : TemplateNode;
/// <summary>if, or with when <paramref name="With"/> (the condition becomes dot); else-if chains nest in Else.</summary>
internal sealed record IfNode(Pipe Cond, List<TemplateNode> Then, List<TemplateNode>? Else, bool With) : TemplateNode;
internal sealed record RangeNode(Pipe Over, List<TemplateNode> Body, List<TemplateNode>? Else) : TemplateNode;
internal sealed record IncludeNode(string Name, Pipe? Arg) : TemplateNode;
internal sealed record LoopNode(bool IsBreak) : TemplateNode;

/// <summary>A pipeline: variables to declare (:=) or assign (=), then commands joined by '|'.</summary>
internal sealed record Pipe(IReadOnlyList<string> Vars, bool Declare, IReadOnlyList<Command> Commands);
internal sealed record Command(IReadOnlyList<Operand> Args);

internal abstract record Operand;
internal sealed record Constant(object Value) : Operand;
internal sealed record Nil : Operand;
internal sealed record Dot : Operand;
internal sealed record Variable(string Name) : Operand;
internal sealed record FuncName(string Name) : Operand;
internal sealed record SubPipe(Pipe Pipe) : Operand;
internal sealed record FieldAccess(Operand Receiver, IReadOnlyList<string> Names) : Operand;

/// <summary>Splits a template into text and action bodies: trim markers applied, comments dropped.</summary>
internal static class TemplateLexer
{
    public static List<(bool IsAction, string Text)> Lex(string src)
    {
        var tokens = new List<(bool, string)>();
        var pos = 0;
        var trimNext = false;
        while (true)
        {
            var open = src.IndexOf("{{", pos, StringComparison.Ordinal);
            var text = open < 0 ? src[pos..] : src[pos..open];
            if (trimNext) text = text.TrimStart(Spaces);
            if (open < 0) return AddText(tokens, text);
            var start = open + 2;
            if (IsTrimMarker(src, start)) { text = text.TrimEnd(Spaces); start++; }
            AddText(tokens, text);
            var close = FindClose(src, start);
            (var body, trimNext) = ActionBody(src[start..close]);
            if (!body.StartsWith("/*", StringComparison.Ordinal)) tokens.Add((true, body));
            pos = close + 2;
        }
    }

    private static readonly char[] Spaces = [' ', '\t', '\r', '\n'];

    private static List<(bool, string)> AddText(List<(bool, string)> tokens, string text)
    {
        if (text.Length > 0) tokens.Add((false, text));
        return tokens;
    }

    /// <summary>"{{- " trims the text before; "-" must be followed by a space, so "{{-1}}" is the number -1.</summary>
    private static bool IsTrimMarker(string src, int i) => i + 1 < src.Length && src[i] == '-' && char.IsWhiteSpace(src[i + 1]);

    /// <summary>The "}}" closing the action at <paramref name="start"/>; quoted strings may contain "}}".</summary>
    private static int FindClose(string src, int start)
    {
        for (var i = start; i + 1 < src.Length; i++)
        {
            if (src[i] is '"' or '`' or '\'') i = ClosingQuote(src, i);
            else if (src[i] == '}' && src[i + 1] == '}') return i;
        }
        throw new RuleGoException("template: unclosed action");
    }

    private static int ClosingQuote(string src, int open)
    {
        var quote = src[open];
        for (var i = open + 1; i < src.Length; i++)
        {
            if (src[i] == '\\' && quote != '`') i++;
            else if (src[i] == quote) return i;
        }
        return src.Length;
    }

    /// <summary>The action's text, and whether it ends with " -}}", which trims the text after.</summary>
    private static (string Body, bool TrimNext) ActionBody(string raw)
    {
        var trimNext = raw.Length >= 2 && raw[^1] == '-' && char.IsWhiteSpace(raw[^2]);
        return ((trimNext ? raw[..^1] : raw).Trim(), trimNext);
    }
}

/// <summary>Builds the node tree from the lexer's tokens; checks functions, declarations and break/continue placement.</summary>
internal sealed class TemplateParser
{
    private readonly List<(bool IsAction, string Text)> _tokens;
    private readonly Func<string, bool> _isFunc;
    private readonly Dictionary<string, Func<string, TemplateNode?>> _keywords;
    private readonly Dictionary<string, List<TemplateNode>> _defines = [];
    private int _next;
    private int _rangeDepth;

    private TemplateParser(string src, Func<string, bool> isFunc)
    {
        _tokens = TemplateLexer.Lex(src);
        _isFunc = isFunc;
        _keywords = new(StringComparer.Ordinal)
        {
            ["if"] = rest => ParseBranch(rest, with: false),
            ["with"] = rest => ParseBranch(rest, with: true),
            ["range"] = ParseRange,
            ["define"] = rest => ParseDefine(rest, isBlock: false),
            ["block"] = rest => ParseDefine(rest, isBlock: true),
            ["template"] = ParseInclude,
            ["break"] = rest => ParseLoop("break", rest),
            ["continue"] = rest => ParseLoop("continue", rest),
        };
    }

    public static TemplateTree Parse(string src, Func<string, bool> isFunc)
    {
        var parser = new TemplateParser(src, isFunc);
        var root = parser.ParseList(out var end);
        if (end.Length > 0) throw new RuleGoException($"template: unexpected {{{{{end}}}}}");
        return new(root, parser._defines);
    }

    /// <summary>Nodes up to an {{end}} or {{else ...}}, returned in <paramref name="end"/>; "" at the end of input.</summary>
    private List<TemplateNode> ParseList(out string end)
    {
        var list = new List<TemplateNode>();
        while (_next < _tokens.Count)
        {
            var (isAction, text) = _tokens[_next++];
            if (!isAction) { list.Add(new TextNode(text)); continue; }
            var word = text.Split([' ', '\t', '\r', '\n', '('], 2)[0];
            if (word is "end" or "else") { end = text; return list; }
            if (ParseAction(word, text) is { } node) list.Add(node);
        }
        end = "";
        return list;
    }

    private TemplateNode? ParseAction(string word, string text) =>
        _keywords.TryGetValue(word, out var parse) ? parse(text[word.Length..].Trim()) : new ActionNode(ParsePipe(text, maxVars: 1));

    private Pipe ParsePipe(string text, int maxVars) => new PipeReader(text, _isFunc).Parse(maxVars);

    /// <summary>Nodes up to {{end}}; anything else closing them is an error.</summary>
    private List<TemplateNode> ParseUntilEnd(string keyword)
    {
        var list = ParseList(out var end);
        return end == "end" ? list : throw new RuleGoException($"template: expected end of {keyword}; found {(end.Length == 0 ? "EOF" : end)}");
    }

    private IfNode ParseBranch(string cond, bool with)
    {
        var pipe = ParsePipe(cond, maxVars: 1);
        var then = ParseBody(out var end);
        return new(pipe, then, end == "end" ? null : ParseElse(end["else".Length..].Trim()), with);
    }

    /// <summary>A body up to its {{end}} or {{else ...}}; running out of template first is an error.</summary>
    private List<TemplateNode> ParseBody(out string end)
    {
        var body = ParseList(out end);
        return end.Length > 0 ? body : throw new RuleGoException("template: unexpected EOF");
    }

    /// <summary>{{else}}, {{else if ...}} or {{else with ...}}; a chain shares the one {{end}}.</summary>
    private List<TemplateNode> ParseElse(string rest)
    {
        if (rest.StartsWith("if ", StringComparison.Ordinal)) return [ParseBranch(rest[3..], with: false)];
        if (rest.StartsWith("with ", StringComparison.Ordinal)) return [ParseBranch(rest[5..], with: true)];
        return ParseUntilEnd("else");
    }

    private RangeNode ParseRange(string rest)
    {
        var over = ParsePipe(rest, maxVars: 2);
        _rangeDepth++;
        var body = ParseBody(out var end);
        _rangeDepth--;
        return new(over, body, end == "end" ? null : ParseUntilEnd("range"));
    }

    /// <summary>define and block: the body is stored by name; a block is also included here.</summary>
    private IncludeNode? ParseDefine(string rest, bool isBlock)
    {
        var reader = new PipeReader(rest, _isFunc);
        var name = reader.ReadName();
        var outerDepth = _rangeDepth;
        _rangeDepth = 0;
        _defines[name] = ParseUntilEnd("define");
        _rangeDepth = outerDepth;
        return isBlock ? new(name, reader.Parse(maxVars: 0)) : null;
    }

    private IncludeNode ParseInclude(string rest)
    {
        var reader = new PipeReader(rest, _isFunc);
        var name = reader.ReadName();
        return new(name, reader.AtEnd ? null : reader.Parse(maxVars: 0));
    }

    private LoopNode ParseLoop(string keyword, string rest)
    {
        if (rest.Length > 0) throw new RuleGoException($"template: unexpected {rest} in {{{{{keyword}}}}}");
        if (_rangeDepth == 0) throw new RuleGoException($"template: {{{{{keyword}}}}} outside {{{{range}}}}");
        return new(keyword == "break");
    }
}

/// <summary>Reads one action's pipeline: declarations, commands, operands and Go constants.</summary>
internal sealed class PipeReader(string s, Func<string, bool> isFunc)
{
    private int _i;

    public bool AtEnd { get { Skip(); return _i >= s.Length; } }

    private char Peek => _i < s.Length ? s[_i] : '\0';

    private void Skip() { while (_i < s.Length && char.IsWhiteSpace(s[_i])) _i++; }

    public string ReadName() => ReadOperand() is Constant { Value: string name } ? name : throw new RuleGoException("template: missing name");

    public Pipe Parse(int maxVars) => ParsePipe(maxVars, nested: false);

    private Pipe ParsePipe(int maxVars, bool nested)
    {
        var (vars, declare) = ReadDeclaration();
        if (vars.Count > maxVars) throw new RuleGoException("template: too many declarations in command");
        var commands = ReadCommands(nested);
        for (var c = 1; c < commands.Count; c++)
            if (commands[c].Args[0] is Constant or Nil or Dot) throw new RuleGoException($"template: non executable command in pipeline stage {c + 1}");
        return new(vars, declare, commands);
    }

    /// <summary>"$a :=", "$a, $b :=" or "$a ="; anything else leaves the position where it was.</summary>
    private (List<string> Vars, bool Declare) ReadDeclaration()
    {
        Skip();
        var save = _i;
        var vars = new List<string>();
        while (Peek == '$')
        {
            vars.Add(ReadVariableName());
            Skip();
            if (Peek != ',') break;
            _i++;
            Skip();
        }
        if (vars.Count > 0 && s.AsSpan(_i).StartsWith(":=")) { _i += 2; return (vars, true); }
        if (vars.Count > 0 && Peek == '=') { _i++; return (vars, false); }
        _i = save;
        return ([], false);
    }

    private List<Command> ReadCommands(bool nested)
    {
        var commands = new List<Command>();
        var args = new List<Operand>();
        while (true)
        {
            Skip();
            if (_i >= s.Length || (nested && Peek == ')')) break;
            if (Peek == '|') { _i++; commands.Add(Finish(args)); args = []; continue; }
            args.Add(ReadOperand());
        }
        commands.Add(Finish(args));
        return commands;
    }

    private static Command Finish(List<Operand> args) => args.Count > 0 ? new(args) : throw new RuleGoException("template: missing value for command");

    private Operand ReadOperand()
    {
        Skip();
        return Peek switch
        {
            '(' => WithFields(ReadSubPipe()),
            '.' => WithFields(new Dot()),
            '$' => WithFields(new Variable(ReadVariableName())),
            '"' => ReadQuoted(),
            '`' => ReadRaw(),
            '\'' => ReadChar(),
            _ => Word(ReadWord()),
        };
    }

    private SubPipe ReadSubPipe()
    {
        _i++;
        var pipe = ParsePipe(maxVars: 1, nested: true);
        if (_i >= s.Length) throw new RuleGoException("template: unclosed left paren");
        _i++;
        return new(pipe);
    }

    /// <summary>".a.b" after an operand; a lone "." is dot itself.</summary>
    private Operand WithFields(Operand receiver)
    {
        var names = new List<string>();
        while (Peek == '.')
        {
            var start = ++_i;
            while (_i < s.Length && IsNameChar(s[_i])) _i++;
            if (_i == start) break;
            names.Add(s[start.._i]);
        }
        return names.Count == 0 ? receiver : new FieldAccess(receiver, names);
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private string ReadVariableName()
    {
        var start = _i++;
        while (_i < s.Length && IsNameChar(s[_i])) _i++;
        return s[start.._i];
    }

    private Constant ReadQuoted()
    {
        var start = _i++;
        while (_i < s.Length && s[_i] != '"') _i += s[_i] == '\\' ? 2 : 1;
        if (_i >= s.Length) throw new RuleGoException("template: unterminated quoted string");
        return new(GoJson.Parse(s[start..++_i])!);
    }

    private Constant ReadRaw()
    {
        var end = s.IndexOf('`', _i + 1);
        if (end < 0) throw new RuleGoException("template: unterminated raw quoted string");
        var text = s[(_i + 1)..end];
        _i = end + 1;
        return new(text);
    }

    private static readonly Dictionary<char, long> CharEscapes = new()
    {
        ['a'] = 7, ['b'] = 8, ['f'] = 12, ['n'] = 10, ['r'] = 13, ['t'] = 9, ['v'] = 11, ['\\'] = '\\', ['\''] = '\'', ['"'] = '"',
    };

    /// <summary>A character constant such as 'a' or '\n': its code point, an int.</summary>
    private Constant ReadChar()
    {
        var end = _i + 1;
        while (end < s.Length && s[end] != '\'') end += s[end] == '\\' ? 2 : 1;
        var body = s[Math.Min(_i + 1, s.Length)..Math.Min(end, s.Length)];
        _i = end + 1;
        if (body is ['\\', var e] && CharEscapes.TryGetValue(e, out var escaped)) return new(escaped);
        if (body.Length > 0 && Rune.DecodeFromUtf16(body, out var rune, out var used) == System.Buffers.OperationStatus.Done && used == body.Length) return new((long)rune.Value);
        throw new RuleGoException($"template: malformed character constant: '{body}'");
    }

    private string ReadWord()
    {
        var start = _i;
        while (_i < s.Length && IsWordChar(s[_i])) _i++;
        return _i > start ? s[start.._i] : throw new RuleGoException($"template: unexpected \"{Peek}\" in command");
    }

    private static bool IsWordChar(char c) => !char.IsWhiteSpace(c) && c is not (')' or '|' or '(');

    private Operand Word(string w)
    {
        if (char.IsLetter(w[0]) || w[0] == '_') return Identifier(w);
        return GoNumber.Parse(w) is { } n ? new Constant(n) : throw new RuleGoException($"template: unexpected \"{w}\" in command");
    }

    private Operand Identifier(string w) => w switch
    {
        "true" => new Constant(true),
        "false" => new Constant(false),
        "nil" => new Nil(),
        _ => isFunc(w) ? new FuncName(w) : throw new RuleGoException($"template: function \"{w}\" not defined"),
    };
}

/// <summary>Go number literals: signs, underscores, 0x/0o/0b and leading-0 octal integers, decimal floats.</summary>
internal static class GoNumber
{
    public static object? Parse(string word)
    {
        var text = word.Replace("_", "", StringComparison.Ordinal);
        var unsigned = Unsigned(text);
        var (radix, digits) = Radix(unsigned);
        if (radix != 10) return Prefixed(digits, radix, negative: text[0] == '-');
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
        return IsDecimalFloat(unsigned) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static string Unsigned(string text) => text.Length > 0 && text[0] is '+' or '-' ? text[1..] : text;

    private static long? Prefixed(string digits, int radix, bool negative) => Integer(digits, radix) is { } n ? (negative ? -n : n) : null;

    private static (int Radix, string Digits) Radix(string s)
    {
        if (s.Length < 2 || s[0] != '0') return (10, s);
        return char.ToLowerInvariant(s[1]) switch
        {
            'x' => (16, s[2..]),
            'o' => (8, s[2..]),
            'b' => (2, s[2..]),
            _ => s.All(char.IsAsciiDigit) ? (8, s[1..]) : (10, s),
        };
    }

    private static long? Integer(string digits, int radix)
    {
        if (digits.Length == 0) return null;
        long value = 0;
        foreach (var c in digits)
        {
            var d = char.IsAsciiDigit(c) ? c - '0' : char.IsAsciiLetter(c) ? char.ToLowerInvariant(c) - 'a' + 10 : radix;
            if (d >= radix || value > (long.MaxValue - d) / radix) return null;
            value = value * radix + d;
        }
        return value;
    }

    /// <summary>Digits, '.', and an exponent; rejects .NET-only spellings such as "Infinity".</summary>
    private static bool IsDecimalFloat(string s) => s.Length > 0 && s.All(c => char.IsAsciiDigit(c) || c is '.' or 'e' or 'E' or '+' or '-');
}
