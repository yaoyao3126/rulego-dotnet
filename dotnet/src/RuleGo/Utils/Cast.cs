namespace RuleGo.Utils;

public static class Cast
{
    public static int ToInt(object? v) => TryToInt64(v, out var r) ? (int)r : 0;
    public static long ToInt64(object? v) => TryToInt64(v, out var r) ? r : 0;
    public static double ToFloat64(object? v) => TryToFloat64(v, out var r) ? r : 0;
    public static bool ToBool(object? v) => TryToBool(v, out var r) && r;
    public static string ToString(object? v) => Str.ToString(v);

    private static readonly HashSet<Type> Integers = [typeof(int), typeof(long), typeof(short), typeof(byte), typeof(sbyte), typeof(uint), typeof(ushort), typeof(ulong)];

    private static bool IsInteger(object? v) => v is not null && Integers.Contains(v.GetType());
    private static bool IsNumber(object? v) => v is double or float || IsInteger(v);

    /// <summary>cast.ToInt64E: decimal text, a float truncated, any integer (uint64 wrapping).</summary>
    public static bool TryToInt64(object? value, out long r)
    {
        if (value is string s) return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out r);
        r = value switch
        {
            double d => (long)d,
            float f => (long)f,
            ulong u => unchecked((long)u),
            _ when IsInteger(value) => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            _ => 0,
        };
        return IsNumber(value);
    }

    public static bool TryToFloat64(object? value, out double r)
    {
        if (value is string s) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out r);
        r = IsNumber(value) ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0;
        return IsNumber(value);
    }

    public static bool TryToBool(object? value, out bool r)
    {
        if (value is string s) return TryParseBool(s, out r);
        r = value switch
        {
            bool b => b,
            // Go compares the boxed value with an untyped int constant here, so any non-int numeric is "true".
            int i => i != 0,
            _ when IsNumber(value) => Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0,
            _ => false,
        };
        return value is bool || IsNumber(value);
    }

    /// <summary>A TimeSpan, Go duration text, or an integer count of nanoseconds.</summary>
    public static bool TryToDuration(object? value, out TimeSpan r)
    {
        if (value is string s) return GoTime.TryParseDuration(s, out r);
        r = value switch
        {
            TimeSpan t => t,
            _ when IsInteger(value) => TimeSpan.FromTicks(Convert.ToInt64(value, CultureInfo.InvariantCulture) / 100),
            _ => default,
        };
        return value is TimeSpan || IsInteger(value);
    }

    /// <summary>
    /// Go's ConvertIntToTime: a Unix timestamp in the given unit. Units other than second, millisecond, microsecond and
    /// nanosecond are read as seconds. Nanoseconds are truncated to the 100 ns resolution of <see cref="DateTimeOffset"/>.
    /// </summary>
    public static DateTimeOffset ConvertIntToTime(long timestamp, TimeUnit unit) => unit switch
    {
        TimeUnit.Millisecond => DateTimeOffset.FromUnixTimeMilliseconds(timestamp),
        TimeUnit.Microsecond => DateTimeOffset.UnixEpoch.AddTicks(timestamp * (TimeSpan.TicksPerMillisecond / 1000)),
        TimeUnit.Nanosecond => DateTimeOffset.UnixEpoch.AddTicks(timestamp / 100),
        _ => DateTimeOffset.FromUnixTimeSeconds(timestamp),
    };

    /// <summary>strconv.ParseBool.</summary>
    public static bool TryParseBool(string s, out bool r)
    {
        r = TrueWords.Contains(s);
        return r || FalseWords.Contains(s);
    }

    private static readonly HashSet<string> TrueWords = new(StringComparer.Ordinal) { "1", "t", "T", "true", "TRUE", "True" };
    private static readonly HashSet<string> FalseWords = new(StringComparer.Ordinal) { "0", "f", "F", "false", "FALSE", "False" };
}

/// <summary>Time units of Go's time.Duration constants, for <see cref="Cast.ConvertIntToTime"/>.</summary>
public enum TimeUnit { Nanosecond, Microsecond, Millisecond, Second, Minute, Hour }
