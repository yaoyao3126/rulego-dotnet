using System.Collections;
namespace RuleGo.Utils;

/// <summary>
/// Go's fmt for the values RuleGo passes around: long/int (Go int), double (float64), string, bool, null (nil),
/// byte[], lists and string-keyed maps. Sprint, Sprintln and Sprintf with the flags + - # space 0, width, precision,
/// <c>*</c> and <c>[n]</c>, and Go's error forms: <c>%!d(string=a)</c>, MISSING, EXTRA, NOVERB, BADINDEX.
/// Not supported: %x/%b on floats (hex and binary float forms) and Go-syntax %#v (formatted as %v).
/// </summary>
public static class GoFmt
{
    /// <summary>fmt.Sprint: spaces go between operands when neither is a string.</summary>
    public static string Sprint(IReadOnlyList<object?> args)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0 && args[i] is not string && args[i - 1] is not string) sb.Append(' ');
            sb.Append(V(args[i]));
        }
        return sb.ToString();
    }

    /// <summary>fmt.Sprintln: spaces between all operands, then a newline.</summary>
    public static string Sprintln(IReadOnlyList<object?> args) => string.Join(' ', args.Select(V)) + "\n";

    /// <summary>%v of one value.</summary>
    public static string V(object? v) => Format(v, Spec.Of('v'));

    public static string Sprintf(string format, IReadOnlyList<object?> args) => new Printer(format, args).Run();

    private static readonly Dictionary<Type, string> ScalarTypeNames = new()
    {
        [typeof(long)] = "int", [typeof(int)] = "int", [typeof(double)] = "float64", [typeof(float)] = "float32",
        [typeof(string)] = "string", [typeof(bool)] = "bool", [typeof(byte[])] = "[]uint8",
    };

    /// <summary>The Go type name %T prints for a value.</summary>
    public static string TypeName(object? v) => v switch
    {
        null => "<nil>",
        _ when ScalarTypeNames.TryGetValue(v.GetType(), out var name) => name,
        IReadOnlyDictionary<string, string> => "map[string]string",
        IDictionary => "map[string]interface {}",
        IList => "[]interface {}",
        _ => v.GetType().Name,
    };

    /// <summary>One verb's flags, width and precision; -1 means absent.</summary>
    internal readonly record struct Spec(char Verb, bool Plus = false, bool Minus = false, bool Sharp = false, bool Space = false,
        bool Zero = false, int Width = -1, int Precision = -1)
    {
        public static Spec Of(char verb) => new(verb);
    }

    /// <summary>One argument. %v ignores the + and # flags: Go keeps them for struct fields and Go syntax.</summary>
    internal static string Format(object? arg, Spec s) => s.Verb == 'v' ? FormatArg(arg, s with { Plus = false, Sharp = false }) : FormatArg(arg, s);

    private static string FormatArg(object? arg, Spec s) => arg switch
    {
        _ when s.Verb == 'T' => Pad(TypeName(arg), s),
        null => s.Verb == 'v' ? Pad("<nil>", s) : BadVerb(arg, s),
        bool b => FormatBool(b, s),
        string str => FormatString(str, s),
        byte[] bytes => FormatBytes(bytes, s),
        _ => GoFmtNumbers.TryFormat(arg, s) ?? FormatComposite(arg, s),
    };

    private static string FormatBool(bool b, Spec s) => s.Verb is 'v' or 't' ? Pad(b ? "true" : "false", s) : BadVerb(b, s);

    private static string FormatComposite(object arg, Spec s) => arg switch
    {
        IReadOnlyDictionary<string, string> sm => FormatMap(sm.Select(p => ((object)p.Key, (object?)p.Value)), s),
        IDictionary m => FormatMap(m.Keys.Cast<object>().Select(k => (k, m[k])), s),
        IList l => "[" + string.Join(' ', l.Cast<object?>().Select(x => Element(x, s))) + "]",
        _ => s.Verb is 'v' or 's' ? Pad(Str.ToString(arg), s) : BadVerb(arg, s),
    };

    /// <summary>Go's form for a verb that does not apply: <c>%!d(string=a)</c>, or <c>%!d(&lt;nil&gt;)</c>.</summary>
    internal static string BadVerb(object? arg, Spec s) => arg is null ? $"%!{s.Verb}(<nil>)" : $"%!{s.Verb}({TypeName(arg)}={V(arg)})";

    /// <summary>Pads to the width in runes: spaces, or zeros when the 0 flag applies; on the right with the - flag.</summary>
    internal static string Pad(string text, Spec s)
    {
        var missing = s.Width - text.EnumerateRunes().Count();
        if (missing <= 0) return text;
        if (s.Minus) return text + new string(' ', missing);
        return new string(s.Zero ? '0' : ' ', missing) + text;
    }

    private static string FormatString(string str, Spec s) => s.Verb switch
    {
        's' or 'v' => Pad(s.Precision >= 0 ? Truncate(str, s.Precision) : str, s),
        'q' => Pad(Quote(s.Precision >= 0 ? Truncate(str, s.Precision) : str), s),
        'x' or 'X' => Pad(Hex(Encoding.UTF8.GetBytes(str), s), s),
        _ => BadVerb(str, s),
    };

    private static string FormatBytes(byte[] bytes, Spec s) => s.Verb switch
    {
        's' => Pad(Encoding.UTF8.GetString(bytes), s),
        'q' => Pad(Quote(Encoding.UTF8.GetString(bytes)), s),
        'x' or 'X' => Pad(Hex(bytes, s), s),
        _ => "[" + string.Join(' ', bytes.Select(b => GoFmtNumbers.Integer(b, s))) + "]",
    };

    /// <summary>Go prints map entries sorted by key, each key and value with the same verb.</summary>
    private static string FormatMap(IEnumerable<(object Key, object? Value)> entries, Spec s) =>
        "map[" + string.Join(' ', entries.OrderBy(e => e.Key.ToString(), StringComparer.Ordinal).Select(e => $"{Element(e.Key, s)}:{Element(e.Value, s)}")) + "]";

    /// <summary>Inside a list or map a nil prints as &lt;nil&gt; whatever the verb.</summary>
    private static string Element(object? x, Spec s) => x is null ? Pad("<nil>", s) : FormatArg(x, s);

    private static string Truncate(string str, int runes) => string.Concat(str.EnumerateRunes().Take(runes));

    /// <summary>%x of bytes: with the space flag each byte stands apart and carries the # prefix.</summary>
    private static string Hex(byte[] bytes, Spec s)
    {
        var prefix = !s.Sharp ? "" : s.Verb == 'X' ? "0X" : "0x";
        var digits = bytes.Select(b => b.ToString(s.Verb == 'X' ? "X2" : "x2", CultureInfo.InvariantCulture));
        if (s.Space) return string.Join(' ', digits.Select(d => prefix + d));
        return bytes.Length == 0 ? "" : prefix + string.Concat(digits);
    }

    /// <summary>strconv.Quote: Go escapes, printable Unicode kept.</summary>
    internal static string Quote(string str)
    {
        var sb = new StringBuilder("\"");
        foreach (var r in str.EnumerateRunes()) sb.Append(EscapeRune(r, '"'));
        return sb.Append('"').ToString();
    }

    private static readonly Dictionary<int, string> Escapes = new()
    {
        ['\a'] = "\\a", ['\b'] = "\\b", ['\f'] = "\\f", ['\n'] = "\\n", ['\r'] = "\\r", ['\t'] = "\\t", ['\v'] = "\\v", ['\\'] = "\\\\",
    };

    /// <summary>One rune of a Go quoted literal: named escapes, \x for ASCII controls, \u or \U for other controls.</summary>
    internal static string EscapeRune(Rune r, char quote) => r.Value switch
    {
        _ when Escapes.TryGetValue(r.Value, out var named) => named,
        _ when r.Value == quote => "\\" + quote,
        < 0x20 or 0x7f => $"\\x{r.Value:x2}",
        _ when Rune.IsControl(r) => r.Value > 0xffff ? $"\\U{r.Value:x8}" : $"\\u{r.Value:x4}",
        _ => r.ToString(),
    };

    /// <summary>The state of one Sprintf call, following Go's doPrintf.</summary>
    private sealed class Printer(string format, IReadOnlyList<object?> args)
    {
        private readonly StringBuilder _out = new();
        private int _i, _arg;
        private bool _reordered, _goodArgNum;

        public string Run()
        {
            while (_i < format.Length)
            {
                var next = format.IndexOf('%', _i);
                if (next < 0) { _out.Append(format, _i, format.Length - _i); break; }
                _out.Append(format, _i, next - _i);
                _i = next + 1;
                Directive();
            }
            if (!_reordered && _arg < args.Count) AppendExtra();
            return _out.ToString();
        }

        private void Directive()
        {
            _goodArgNum = true;
            var s = Flags();
            var afterIndex = ArgIndex();
            Width(ref s, ref afterIndex);
            Precision(ref s, ref afterIndex);
            if (!afterIndex) ArgIndex();
            if (_i >= format.Length) { _out.Append("%!(NOVERB)"); return; }
            var verb = Rune.GetRuneAt(format, _i);
            _i += verb.Utf16SequenceLength;
            Verb(verb.Value <= char.MaxValue ? (char)verb.Value : '?', s);
        }

        private void Verb(char verb, Spec s)
        {
            if (verb == '%') _out.Append('%');
            else if (!_goodArgNum) _out.Append($"%!{verb}(BADINDEX)");
            else if (_arg >= args.Count) _out.Append($"%!{verb}(MISSING)");
            else _out.Append(Format(args[_arg++], s with { Verb = verb }));
        }

        private Spec Flags()
        {
            var s = Spec.Of('v');
            for (; _i < format.Length; _i++)
            {
                switch (format[_i])
                {
                    case '+': s = s with { Plus = true }; break;
                    case '-': s = s with { Minus = true, Zero = false }; break;
                    case '#': s = s with { Sharp = true }; break;
                    case ' ': s = s with { Space = true }; break;
                    case '0': s = s with { Zero = !s.Minus }; break;
                    default: return s;
                }
            }
            return s;
        }

        /// <summary>An explicit argument index [n]; returns whether one was read.</summary>
        private bool ArgIndex()
        {
            if (_i >= format.Length || format[_i] != '[') return false;
            _reordered = true;
            var close = format.IndexOf(']', _i);
            if (close < 0) { _goodArgNum = false; _i++; return false; }
            var ok = int.TryParse(format.AsSpan(_i + 1, close - _i - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= args.Count;
            _i = close + 1;
            if (!ok) { _goodArgNum = false; return true; }
            _arg = n - 1;
            return true;
        }

        private void Width(ref Spec s, ref bool afterIndex)
        {
            if (_i < format.Length && format[_i] == '*')
            {
                _i++;
                afterIndex = false;
                if (TakeIntArg() is not { } w) _out.Append("%!(BADWIDTH)");
                else s = w < 0 ? s with { Width = -w, Minus = true, Zero = false } : s with { Width = w };
                return;
            }
            if (Number() is { } width) { s = s with { Width = width }; if (afterIndex) _goodArgNum = false; }
        }

        private void Precision(ref Spec s, ref bool afterIndex)
        {
            if (_i >= format.Length || format[_i] != '.') return;
            _i++;
            if (afterIndex) _goodArgNum = false;
            afterIndex = ArgIndex();
            if (_i < format.Length && format[_i] == '*')
            {
                _i++;
                afterIndex = false;
                // A negative precision is as bad as a missing one.
                if (TakeIntArg() is { } p and >= 0) s = s with { Precision = p };
                else _out.Append("%!(BADPREC)");
                return;
            }
            s = s with { Precision = Number() ?? 0 };
        }

        private int? Number()
        {
            var start = _i;
            while (_i < format.Length && char.IsAsciiDigit(format[_i])) _i++;
            return _i > start ? int.Parse(format.AsSpan(start, _i - start), CultureInfo.InvariantCulture) : null;
        }

        private int? TakeIntArg()
        {
            if (_arg >= args.Count) return null;
            return args[_arg++] is long or int ? Convert.ToInt32(args[_arg - 1], CultureInfo.InvariantCulture) : null;
        }

        private void AppendExtra() =>
            _out.Append("%!(EXTRA ").Append(string.Join(", ", args.Skip(_arg).Select(a => a is null ? "<nil>" : $"{TypeName(a)}={V(a)}"))).Append(')');
    }
}

/// <summary>Go's fmtInteger and fmtFloat: sign, prefix, zero padding after the sign, %e/%f/%g digits.</summary>
internal static class GoFmtNumbers
{
    /// <summary>Go int and float64 values, or null for any other argument.</summary>
    public static string? TryFormat(object arg, GoFmt.Spec s) => arg switch
    {
        long n => Integer(n, s),
        int n => Integer(n, s),
        double d => Float(d, s),
        float f => Float(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture), s),
        _ => null,
    };

    public static string Integer(long n, GoFmt.Spec s)
    {
        if ("dvboOxX".Contains(s.Verb, StringComparison.Ordinal)) return Radix(n, s);
        if ("cqU".Contains(s.Verb, StringComparison.Ordinal)) return Character(n, s);
        return GoFmt.BadVerb(n, s);
    }

    private static string Radix(long n, GoFmt.Spec s)
    {
        var text = Digits(n, RadixOf(s.Verb), Prefix(n, s), s);
        return s.Verb == 'X' ? text.ToUpperInvariant() : text;
    }

    private static int RadixOf(char verb) => verb switch { 'b' => 2, 'o' or 'O' => 8, 'x' or 'X' => 16, _ => 10 };

    /// <summary>The # flag's prefix; %O always has one, and %#o of zero has none.</summary>
    private static string Prefix(long n, GoFmt.Spec s) => s.Verb switch
    {
        'O' => "0o",
        _ when !s.Sharp => "",
        'b' => "0b",
        'o' => n == 0 ? "" : "0",
        'x' or 'X' => "0x",
        _ => "",
    };

    /// <summary>%c, %q and %U of a code point; one that is not a rune prints as U+FFFD.</summary>
    private static string Character(long n, GoFmt.Spec s)
    {
        var rune = n is >= 0 and <= 0x10FFFF && Rune.IsValid((int)n) ? new Rune((int)n) : Rune.ReplacementChar;
        return s.Verb switch
        {
            'c' => GoFmt.Pad(rune.ToString(), s),
            'q' => GoFmt.Pad("'" + GoFmt.EscapeRune(rune, '\'') + "'", s),
            _ => GoFmt.Pad("U+" + n.ToString("X4", CultureInfo.InvariantCulture), s),
        };
    }

    private static string Digits(long n, int radix, string prefix, GoFmt.Spec s)
    {
        var magnitude = n == long.MinValue ? (ulong)long.MaxValue + 1 : (ulong)Math.Abs(n);
        var digits = magnitude == 0 && s.Precision == 0 ? "" : ToBase(magnitude, radix);
        var sign = Sign(n < 0, s);
        if (s.Precision >= 0) digits = digits.PadLeft(s.Precision, '0');
        else if (s.Zero && s.Width > 0) digits = digits.PadLeft(s.Width - sign.Length, '0');
        return GoFmt.Pad(sign + prefix + digits, s with { Zero = false });
    }

    private static string ToBase(ulong v, int radix)
    {
        if (v == 0) return "0";
        var sb = new StringBuilder();
        for (; v > 0; v /= (ulong)radix) sb.Insert(0, "0123456789abcdef"[(int)(v % (ulong)radix)]);
        return sb.ToString();
    }

    private static string Sign(bool negative, GoFmt.Spec s) => negative ? "-" : s.Plus ? "+" : s.Space ? " " : "";

    public static string Float(double d, GoFmt.Spec s)
    {
        if (!"veEfFgG".Contains(s.Verb, StringComparison.Ordinal)) return GoFmt.BadVerb(d, s);
        return double.IsFinite(d) ? Finite(d, s) : NonFinite(d, s);
    }

    /// <summary>NaN takes a sign only from + or space; Inf always has one. Neither is zero padded.</summary>
    private static string NonFinite(double d, GoFmt.Spec s)
    {
        var sign = double.IsNaN(d) ? Sign(false, s) : d < 0 ? "-" : s.Space && !s.Plus ? " " : "+";
        return GoFmt.Pad(sign + (double.IsNaN(d) ? "NaN" : "Inf"), s with { Zero = false });
    }

    private static string Finite(double d, GoFmt.Spec s)
    {
        var sign = Sign(double.IsNegative(d), s);
        var body = Body(Math.Abs(d), s);
        if (s.Zero && s.Width > 0) body = body.PadLeft(s.Width - sign.Length, '0');
        return GoFmt.Pad(sign + body, s with { Zero = false });
    }

    private static string Body(double abs, GoFmt.Spec s) => s.Verb switch
    {
        'e' or 'E' => Exponent(abs, s.Precision < 0 ? 6 : s.Precision, s.Verb),
        'f' or 'F' => abs.ToString("F" + (s.Precision < 0 ? 6 : s.Precision), CultureInfo.InvariantCulture),
        'G' => General(abs, s.Precision, 'E'),
        _ => General(abs, s.Precision, 'e'),
    };

    private static string Exponent(double abs, int precision, char e)
    {
        var (digits, exp) = DecimalDigits.Of(abs, precision + 1);
        return Mantissa(digits.PadRight(precision + 1, '0')) + ExponentSuffix(e, exp);
    }

    /// <summary>%g: shortest digits when the precision is absent; %e form when the exponent is &lt; -4 or ≥ the precision (6 for shortest).</summary>
    private static string General(double abs, int precision, char e)
    {
        var (digits, exp) = DecimalDigits.Of(abs, precision == 0 ? 1 : precision);
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        return exp < -4 || exp >= ExponentFrom(precision, digits.Length, exp) ? Mantissa(digits) + ExponentSuffix(e, exp) : Plain(digits, exp);
    }

    /// <summary>strconv's eprec: 6 for shortest, else the precision, cut to the digits when they reach the point.</summary>
    private static int ExponentFrom(int precision, int digits, int exp)
    {
        if (precision < 0) return 6;
        var eprec = Math.Max(precision, 1);
        return eprec > digits && digits >= exp + 1 ? digits : eprec;
    }

    private static string Mantissa(string digits) => digits.Length == 1 ? digits : digits[0] + "." + digits[1..];

    private static string ExponentSuffix(char e, int exp) => $"{e}{(exp < 0 ? '-' : '+')}{Math.Abs(exp):00}";

    /// <summary>Digits d1d2... with the first at 10^exp, written without an exponent.</summary>
    private static string Plain(string digits, int exp)
    {
        if (exp < 0) return "0." + new string('0', -exp - 1) + digits;
        if (digits.Length <= exp + 1) return digits + new string('0', exp + 1 - digits.Length);
        return digits[..(exp + 1)] + "." + digits[(exp + 1)..];
    }

    /// <summary>Significant decimal digits of a non-negative double and the power of ten of the first one.</summary>
    private static class DecimalDigits
    {
        /// <param name="significant">Digits to round to; negative for the shortest that round-trips.</param>
        public static (string Digits, int Exp) Of(double abs, int significant)
        {
            if (abs == 0) return ("0", 0);
            var text = significant < 0 ? Shortest(abs) : abs.ToString("E" + (significant - 1), CultureInfo.InvariantCulture);
            var ePos = text.IndexOf('E');
            return (text[..ePos].Replace(".", "", StringComparison.Ordinal), int.Parse(text[(ePos + 1)..], CultureInfo.InvariantCulture));
        }

        /// <summary>The shortest round-trip digits ("R"), rewritten in E notation.</summary>
        private static string Shortest(double abs)
        {
            var r = abs.ToString("R", CultureInfo.InvariantCulture);
            var ePos = r.IndexOf('E');
            var exp = ePos < 0 ? 0 : int.Parse(r[(ePos + 1)..], CultureInfo.InvariantCulture);
            var mantissa = ePos < 0 ? r : r[..ePos];
            var dot = mantissa.IndexOf('.');
            var intPart = dot < 0 ? mantissa : mantissa[..dot];
            var digits = (intPart + (dot < 0 ? "" : mantissa[(dot + 1)..])).TrimStart('0');
            var lead = (intPart + (dot < 0 ? "" : mantissa[(dot + 1)..])).Length - digits.Length;
            exp += intPart.Length - 1 - lead;
            return digits[0] + "." + (digits.Length > 1 ? digits[1..] : "0") + "E" + exp.ToString(CultureInfo.InvariantCulture);
        }
    }
}
