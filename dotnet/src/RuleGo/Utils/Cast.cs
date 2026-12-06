namespace RuleGo.Utils;

public static class Cast
{
    public static int ToInt(object? v) => TryToInt64(v, out var r) ? (int)r : 0;
    public static long ToInt64(object? v) => TryToInt64(v, out var r) ? r : 0;
    public static double ToFloat64(object? v) => TryToFloat64(v, out var r) ? r : 0;
    public static bool ToBool(object? v) => TryToBool(v, out var r) && r;
    public static string ToString(object? v) => Str.ToString(v);

    public static bool TryToInt64(object? value, out long r)
    {
        switch (value)
        {
            case string s: return long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out r);
            case double d: r = (long)d; return true;
            case float f: r = (long)f; return true;
            case int or long or short or byte or sbyte or uint or ushort: r = Convert.ToInt64(value, CultureInfo.InvariantCulture); return true;
            case ulong u: r = unchecked((long)u); return true;
            default: r = 0; return false;
        }
    }

    public static bool TryToFloat64(object? value, out double r)
    {
        switch (value)
        {
            case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out r);
            case double or float or int or long or short or byte or sbyte or uint or ushort or ulong: r = Convert.ToDouble(value, CultureInfo.InvariantCulture); return true;
            default: r = 0; return false;
        }
    }

    public static bool TryToBool(object? value, out bool r)
    {
        switch (value)
        {
            case bool b: r = b; return true;
            case string s: return TryParseBool(s, out r);
            // Go compares the boxed value with an untyped int constant here, so any non-int numeric is "true".
            case int i: r = i != 0; return true;
            case double or float or long or short or byte or sbyte or uint or ushort or ulong: r = Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0; return true;
            default: r = false; return false;
        }
    }

    public static bool TryToDuration(object? value, out TimeSpan r)
    {
        switch (value)
        {
            case TimeSpan t: r = t; return true;
            case string s: return GoTime.TryParseDuration(s, out r);
            case int or long or short or byte or sbyte or uint or ushort or ulong: r = TimeSpan.FromTicks(Convert.ToInt64(value, CultureInfo.InvariantCulture) / 100); return true;
            default: r = default; return false;
        }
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
        r = s is "1" or "t" or "T" or "true" or "TRUE" or "True";
        return r || s is "0" or "f" or "F" or "false" or "FALSE" or "False";
    }
}

/// <summary>Time units of Go's time.Duration constants, for <see cref="Cast.ConvertIntToTime"/>.</summary>
public enum TimeUnit { Nanosecond, Microsecond, Millisecond, Second, Minute, Hour }
