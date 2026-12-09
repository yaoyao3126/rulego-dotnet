namespace RuleGo.Utils;

internal enum Tok { Eof, Ident, Number, String, Op, Bracket }
internal readonly record struct Token(Tok Kind, string Text, object? Value, int Pos);

/// <summary>expr-lang's error form: the message, the line and column, and the source.</summary>
internal static class ExprError
{
    public static RuleGoException At(string src, string message, int pos)
    {
        var (line, col) = (1, 0);
        for (var i = 0; i < pos && i < src.Length; i++)
        {
            if (src[i] == '\n') (line, col) = (line + 1, 0);
            else col++;
        }
        return new($"{message} ({line}:{col + 1})\n | {src}");
    }
}

/// <summary>expr-lang tokens: comments skipped, string escapes resolved, numbers parsed, word operators recognised.</summary>
internal sealed class ExprLexer
{
    /// <summary>Words that are operators, except right after "." where they name a member.</summary>
    public static readonly HashSet<string> WordOps = ["or", "and", "in", "not", "matches", "contains", "startsWith", "endsWith", "let", "if", "else"];

    private static readonly HashSet<string> TwoCharOps = ["&&", "||", "==", "!=", "<=", ">=", "..", "**", "??", "?.", "::"];

    private static readonly Dictionary<char, string> SimpleEscapes = new()
    {
        ['n'] = "\n", ['t'] = "\t", ['r'] = "\r", ['a'] = "\a", ['b'] = "\b", ['f'] = "\f", ['v'] = "\v",
        ['\\'] = "\\", ['\''] = "'", ['"'] = "\"", ['`'] = "`", ['?'] = "?",
    };

    private readonly string _src;
    private readonly List<Token> _toks = [];
    private int _i;

    private ExprLexer(string src) => _src = src;

    public static List<Token> Lex(string src)
    {
        var lexer = new ExprLexer(src);
        while (lexer._i < src.Length)
            if (!lexer.SkipSpaceOrComment()) lexer.NextToken();
        lexer._toks.Add(new(Tok.Eof, "EOF", null, src.Length));
        return lexer._toks;
    }

    private RuleGoException Err(string message, int pos) => ExprError.At(_src, message, pos);

    private bool At(string text) => _src.AsSpan(_i).StartsWith(text, StringComparison.Ordinal);

    private char PeekAt(int offset) => _i + offset < _src.Length ? _src[_i + offset] : '\0';

    private void Add(Tok kind, string text, int length, object? value = null)
    {
        _toks.Add(new(kind, text, value, _i));
        _i += length;
    }

    private bool SkipSpaceOrComment()
    {
        if (char.IsWhiteSpace(_src[_i])) { _i++; return true; }
        if (At("//"))
        {
            var newline = _src.IndexOf('\n', _i);
            _i = newline < 0 ? _src.Length : newline;
            return true;
        }
        if (!At("/*")) return false;
        var end = _src.IndexOf("*/", _i + 2, StringComparison.Ordinal);
        if (end < 0) throw Err("unclosed comment", _i);
        _i = end + 2;
        return true;
    }

    private void NextToken()
    {
        var c = _src[_i];
        if (c is '"' or '\'') LexString(c);
        else if (c == '`') LexRaw();
        else if (StartsNumber(c)) LexNumber();
        else if (char.IsLetter(c) || c is '_' or '$') LexWord();
        else if (c == '#') LexPointer();
        else LexOperator(c);
    }

    /// <summary>A digit, or ".5" unless it follows a name (where "." is member access).</summary>
    private bool StartsNumber(char c) =>
        char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(PeekAt(1)) && _toks is not [.., { Kind: Tok.Ident }]);

    private void LexWord()
    {
        var start = _i;
        while (_i < _src.Length && (char.IsLetterOrDigit(_src[_i]) || _src[_i] is '_' or '$')) _i++;
        var word = _src[start.._i];
        var member = _toks is [.., { Kind: Tok.Op, Text: "." or "?." }];
        _toks.Add(new(WordOps.Contains(word) && !member ? Tok.Op : Tok.Ident, word, null, start));
    }

    /// <summary>#, #index, #acc: the current element, its index, the reduce accumulator.</summary>
    private void LexPointer()
    {
        var start = _i++;
        while (_i < _src.Length && (char.IsLetterOrDigit(_src[_i]) || _src[_i] == '_')) _i++;
        _toks.Add(new(Tok.Op, _src[start.._i], null, start));
    }

    private void LexOperator(char c)
    {
        if ("()[]{}".Contains(c, StringComparison.Ordinal)) Add(Tok.Bracket, c.ToString(), 1);
        else if (_i + 1 < _src.Length && TwoCharOps.Contains(_src.Substring(_i, 2))) Add(Tok.Op, _src.Substring(_i, 2), 2);
        else if ("?:,.;|+-*/%^<>!=".Contains(c, StringComparison.Ordinal)) Add(Tok.Op, c.ToString(), 1);
        else throw Err($"unrecognized character: U+{(int)c:X4} '{c}'", _i);
    }

    private void LexRaw()
    {
        var end = _src.IndexOf('`', _i + 1);
        if (end < 0) throw Err("literal not terminated", _i);
        Add(Tok.String, _src[(_i + 1)..end], end + 1 - _i);
    }

    private void LexString(char quote)
    {
        var start = _i++;
        var sb = new StringBuilder();
        while (true)
        {
            if (_i >= _src.Length || _src[_i] == '\n') throw Err("literal not terminated", start);
            var c = _src[_i++];
            if (c == quote) break;
            sb.Append(c == '\\' ? Escape(start) : c.ToString());
        }
        _toks.Add(new(Tok.String, sb.ToString(), null, start));
    }

    private string Escape(int start)
    {
        if (_i >= _src.Length) throw Err("literal not terminated", start);
        var c = _src[_i++];
        if (SimpleEscapes.TryGetValue(c, out var text)) return text;
        if (c is 'x' or 'u' or 'U') return CodePoint(c, start);
        throw Err("unable to unescape string", start);
    }

    /// <summary>\xNN, \uNNNN, \UNNNNNNNN.</summary>
    private string CodePoint(char kind, int start)
    {
        var digits = kind == 'x' ? 2 : kind == 'u' ? 4 : 8;
        if (_i + digits > _src.Length || !int.TryParse(_src.AsSpan(_i, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp))
            throw Err("unable to unescape string", start);
        _i += digits;
        return kind == 'x' ? ((char)cp).ToString() : char.ConvertFromUtf32(cp);
    }

    private void LexNumber()
    {
        var start = _i;
        if (PeekAt(0) == '0' && "xXbBoO".Contains(PeekAt(1), StringComparison.Ordinal)) { LexPrefixed(start); return; }
        SkipDigits();
        var isFloat = ReadFraction();
        isFloat |= ReadExponent();
        if (char.IsLetter(PeekAt(0)) || PeekAt(0) == '_') throw Err($"bad number syntax: \"{_src[start..(_i + 1)]}\"", start);
        AddNumber(_src[start.._i].Replace("_", "", StringComparison.Ordinal), isFloat, start);
    }

    private void SkipDigits()
    {
        while (_i < _src.Length && (char.IsAsciiDigit(_src[_i]) || _src[_i] == '_')) _i++;
    }

    /// <summary>".5" but not the ".." of a range.</summary>
    private bool ReadFraction()
    {
        if (PeekAt(0) != '.' || PeekAt(1) == '.') return false;
        _i++;
        SkipDigits();
        return true;
    }

    private bool ReadExponent()
    {
        if (PeekAt(0) is not ('e' or 'E')) return false;
        _i++;
        if (PeekAt(0) is '+' or '-') _i++;
        while (char.IsAsciiDigit(PeekAt(0))) _i++;
        return true;
    }

    private void AddNumber(string text, bool isFloat, int start)
    {
        if (isFloat)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) throw Err("invalid float literal", start);
            _toks.Add(new(Tok.Number, text, d, start));
        }
        else if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l)) _toks.Add(new(Tok.Number, text, l, start));
        else throw Err("integer literal is too large", start);
    }

    /// <summary>0x, 0b and 0o integers.</summary>
    private void LexPrefixed(int start)
    {
        var radix = char.ToLowerInvariant(_src[_i + 1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
        _i += 2;
        while (_i < _src.Length && (char.IsAsciiHexDigit(_src[_i]) || _src[_i] == '_')) _i++;
        try { _toks.Add(new(Tok.Number, _src[start.._i], Convert.ToInt64(_src[(start + 2).._i].Replace("_", "", StringComparison.Ordinal), radix), start)); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { throw Err($"bad number syntax: \"{_src[start.._i]}\"", start); }
    }
}
