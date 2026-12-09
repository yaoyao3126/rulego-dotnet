namespace RuleGo.Utils;

/// <summary>strconv's float text: the decimal digits of a double and the ways Go writes them.</summary>
internal static class GoStrconv
{
    /// <summary>Significant decimal digits of a non-negative value and the power of ten of the first one.</summary>
    /// <param name="significant">Digits to round to; negative for the shortest that round-trips.</param>
    /// <param name="single">Shortest digits that round-trip as a float32.</param>
    public static (string Digits, int Exp) Digits(double abs, int significant, bool single = false)
    {
        if (abs == 0) return ("0", 0);
        if (significant < 0) return Shortest(single ? ((float)abs).ToString("R", CultureInfo.InvariantCulture) : abs.ToString("R", CultureInfo.InvariantCulture));
        var text = abs.ToString("E" + (significant - 1), CultureInfo.InvariantCulture);
        var e = text.IndexOf('E');
        return (text[..e].Replace(".", "", StringComparison.Ordinal), int.Parse(text[(e + 1)..], CultureInfo.InvariantCulture));
    }

    /// <summary>Digits and exponent of a positive value's round-trip ("R") text, either notation, without trailing zeros.</summary>
    private static (string Digits, int Exp) Shortest(string r)
    {
        var e = r.IndexOf('E');
        var exp = e < 0 ? 0 : int.Parse(r[(e + 1)..], CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? r : r[..e];
        var dot = mantissa.IndexOf('.');
        if (dot < 0) dot = mantissa.Length;
        var all = mantissa.Replace(".", "", StringComparison.Ordinal);
        var digits = all.TrimStart('0');
        return (digits.TrimEnd('0'), exp + dot - 1 - (all.Length - digits.Length));
    }

    /// <summary>d1.d2d3...: the digits with a point after the first.</summary>
    public static string Mantissa(string digits) => digits.Length == 1 ? digits : digits[0] + "." + digits[1..];

    /// <summary>Digits d1d2... with the first at 10^exp, written without an exponent.</summary>
    public static string Plain(string digits, int exp)
    {
        if (exp < 0) return "0." + new string('0', -exp - 1) + digits;
        if (digits.Length <= exp + 1) return digits + new string('0', exp + 1 - digits.Length);
        return digits[..(exp + 1)] + "." + digits[(exp + 1)..];
    }

    /// <summary>strconv.FormatFloat(d, 'f', -1, 64), or 32 when <paramref name="single"/>.</summary>
    public static string FormatPlain(double d, bool single = false)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsInfinity(d)) return d > 0 ? "+Inf" : "-Inf";
        var (digits, exp) = Digits(Math.Abs(d), -1, single);
        return (double.IsNegative(d) ? "-" : "") + Plain(digits, exp);
    }
}
