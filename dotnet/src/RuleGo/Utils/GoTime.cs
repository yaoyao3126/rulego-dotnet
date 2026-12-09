namespace RuleGo.Utils;

/// <summary>Go's time text: RFC 3339 for JSON and time.ParseDuration, at TimeSpan's 100ns resolution.</summary>
public static class GoTime
{
    private static readonly System.Buffers.SearchValues<char> DurationNumber = System.Buffers.SearchValues.Create("0123456789.");

    private static readonly Dictionary<string, ulong> Units = new(StringComparer.Ordinal)
    {
        ["ns"] = 1, ["us"] = 1_000, ["µs"] = 1_000, ["μs"] = 1_000, ["ms"] = 1_000_000, ["s"] = 1_000_000_000, ["m"] = 60_000_000_000, ["h"] = 3_600_000_000_000,
    };

    private const ulong Limit = 1UL << 63;

    /// <summary>time.Time's JSON text: RFC 3339 with the fraction's trailing zeros dropped, Z for UTC.</summary>
    public static string Rfc3339(DateTimeOffset t)
    {
        var frac = (t.Ticks % TimeSpan.TicksPerSecond).ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0');
        var zone = t.Offset == TimeSpan.Zero ? "Z" : t.ToString("zzz", CultureInfo.InvariantCulture);
        return t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + (frac.Length > 0 ? "." + frac : "") + zone;
    }

    /// <summary>time.ParseDuration; Go's error text on failure.</summary>
    public static TimeSpan ParseDuration(string s) => DurationError(s, out var d) is { } error ? throw new RuleGoException(error) : d;

    public static bool TryParseDuration(string? s, out TimeSpan result)
    {
        result = default;
        return s is not null && DurationError(s, out result) is null;
    }

    /// <summary>time.ParseDuration: null with the duration, or Go's error text.</summary>
    internal static string? DurationError(string text, out TimeSpan result)
    {
        result = default;
        var s = text.AsSpan();
        var negative = s.StartsWith("-");
        if (s.StartsWith("-") || s.StartsWith("+")) s = s[1..];
        if (s is "0") return null;
        if (s.IsEmpty) return Invalid(text);
        if (Total(s, text, out var total) is { } error) return error;
        if (!negative && total == Limit) return Invalid(text);
        result = TimeSpan.FromTicks(ToTicks(unchecked(negative ? -(long)total : (long)total)));
        return null;
    }

    /// <summary>The sum of the components in nanoseconds, at most 2^63 so that the negative extreme fits.</summary>
    private static string? Total(ReadOnlySpan<char> s, string text, out ulong total)
    {
        total = 0;
        while (!s.IsEmpty)
        {
            if (Component(ref s, text, out var ns) is { } error) return error;
            total += ns;
            if (total > Limit) return Invalid(text);
        }
        return null;
    }

    private static string Invalid(string text) => $"time: invalid duration \"{text}\"";

    /// <summary>Nanoseconds to ticks, halves away from zero.</summary>
    private static long ToTicks(long ns)
    {
        var (ticks, rest) = Math.DivRem(ns, 100);
        return ticks + (Math.Abs(rest) >= 50 ? Math.Sign(rest) : 0);
    }

    /// <summary>One number and unit, such as "1.5h", consumed from <paramref name="s"/> with Go's checks in Go's order.</summary>
    private static string? Component(ref ReadOnlySpan<char> s, string text, out ulong ns)
    {
        ns = 0;
        if (!(s[0] == '.' || char.IsAsciiDigit(s[0])) || !Number(ref s, out var whole, out var fraction, out var scale)) return Invalid(text);
        var end = s.IndexOfAny(DurationNumber);
        if (end < 0) end = s.Length;
        if (end == 0) return $"time: missing unit in duration \"{text}\"";
        var unit = s[..end].ToString();
        s = s[end..];
        if (!Units.TryGetValue(unit, out var size)) return $"time: unknown unit \"{unit}\" in duration \"{text}\"";
        return Scale(whole, fraction, scale, size, out ns) ? null : Invalid(text);
    }

    /// <summary>Digits, then optionally a point and more digits; false when there are no digits or the whole part overflows.</summary>
    private static bool Number(ref ReadOnlySpan<char> s, out ulong whole, out ulong fraction, out double scale)
    {
        var start = s.Length;
        var fits = LeadingInt(ref s, out whole);
        var hasWhole = s.Length != start;
        (fraction, scale) = (0, 1);
        var hasFraction = false;
        if (s.StartsWith("."))
        {
            s = s[1..];
            var before = s.Length;
            LeadingFraction(ref s, out fraction, out scale);
            hasFraction = s.Length != before;
        }
        return fits && (hasWhole || hasFraction);
    }

    private static bool LeadingInt(ref ReadOnlySpan<char> s, out ulong x)
    {
        x = 0;
        var i = 0;
        for (; i < s.Length && char.IsAsciiDigit(s[i]); i++)
        {
            if (x > Limit / 10) return false;
            x = x * 10 + (ulong)(s[i] - '0');
            if (x > Limit) return false;
        }
        s = s[i..];
        return true;
    }

    /// <summary>Fraction digits as an integer and its power of ten; digits past uint64's precision are dropped.</summary>
    private static void LeadingFraction(ref ReadOnlySpan<char> s, out ulong x, out double scale)
    {
        (x, scale) = (0, 1);
        var overflow = false;
        var i = 0;
        for (; i < s.Length && char.IsAsciiDigit(s[i]); i++)
        {
            if (overflow || x > (Limit - 1) / 10) { overflow = true; continue; }
            var y = x * 10 + (ulong)(s[i] - '0');
            if (y > Limit) { overflow = true; continue; }
            (x, scale) = (y, scale * 10);
        }
        s = s[i..];
    }

    private static bool Scale(ulong whole, ulong fraction, double scale, ulong unit, out ulong ns)
    {
        ns = 0;
        if (whole > Limit / unit) return false;
        ns = whole * unit;
        if (fraction > 0) ns += (ulong)(fraction * (unit / scale));
        return ns <= Limit;
    }
}
