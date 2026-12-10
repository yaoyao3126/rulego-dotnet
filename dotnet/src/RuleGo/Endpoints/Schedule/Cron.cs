namespace RuleGo.Endpoints.Schedule;

/// <summary>Six-field cron (seconds first) plus descriptors such as @hourly and "@every 1m30s", matching robfig/cron semantics.</summary>
public sealed class Cron
{
    private readonly ulong _sec, _min, _hour, _dom, _month, _dow;
    private readonly bool _domStar, _dowStar;
    private readonly TimeSpan _every;

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    private static readonly string[] Days = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    private Cron(TimeSpan every) => _every = every;

    private Cron(string[] f)
    {
        _sec = Field(f[0], 0, 59, []);
        _min = Field(f[1], 0, 59, []);
        _hour = Field(f[2], 0, 23, []);
        _dom = Field(f[3], 1, 31, []);
        _month = Field(f[4], 1, 12, Months);
        _dow = Field(f[5], 0, 6, Days);
        _domStar = f[3][0] is '*' or '?';
        _dowStar = f[5][0] is '*' or '?';
    }

    private static readonly Dictionary<string, string> Descriptors = new(StringComparer.Ordinal)
    {
        ["@yearly"] = "0 0 0 1 1 *", ["@annually"] = "0 0 0 1 1 *", ["@monthly"] = "0 0 0 1 * *", ["@weekly"] = "0 0 0 * * 0",
        ["@daily"] = "0 0 0 * * *", ["@midnight"] = "0 0 0 * * *", ["@hourly"] = "0 0 * * * *",
    };

    /// <summary>robfig/cron with seconds: six fields, a descriptor such as @daily, or "@every duration".</summary>
    public static Cron Parse(string spec)
    {
        spec = spec.Trim();
        if (spec.Length == 0) throw new RuleGoException("empty spec string");
        if (Descriptors.TryGetValue(spec, out var expanded)) return Parse(expanded);
        if (spec.StartsWith('@')) return Every(spec);
        var f = spec.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return f.Length == 6 ? new(f) : throw new RuleGoException($"expected exactly 6 fields, found {f.Length}: [{string.Join(' ', f)}]");
    }

    /// <summary>"@every d": whole seconds, at least one.</summary>
    private static Cron Every(string spec)
    {
        if (!spec.StartsWith("@every ", StringComparison.Ordinal)) throw new RuleGoException($"unrecognized descriptor: {spec}");
        if (GoTime.DurationError(spec[7..], out var d) is { } error) throw new RuleGoException($"failed to parse duration {spec}: {error}");
        return new(d < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(Math.Floor(d.TotalSeconds)));
    }

    /// <summary>A field's comma-separated ranges as a bit set of allowed values.</summary>
    private static ulong Field(string field, int min, int max, string[] names)
    {
        ulong bits = 0;
        foreach (var expr in field.Split(','))
        {
            var (lo, hi, inc) = Range(expr, min, max, names);
            for (var i = lo; i <= hi; i += inc) bits |= 1UL << i;
        }
        return bits;
    }

    /// <summary>"*", "a", "a-b", each optionally "/step"; checked against the field's bounds in robfig's order and words.</summary>
    private static (int Lo, int Hi, int Inc) Range(string expr, int min, int max, string[] names)
    {
        var step = expr.Split('/');
        var (lo, hi) = Bounds(expr, step, min, max, names);
        if (step.Length > 2) throw new RuleGoException($"too many slashes: {expr}");
        var inc = 1;
        if (step.Length == 2 && (!int.TryParse(step[1], out inc) || inc < 1)) throw new RuleGoException($"step of range should be a positive number: {expr}");
        if (lo < min) throw new RuleGoException($"beginning of range ({lo}) below minimum ({min}): {expr}");
        if (hi > max) throw new RuleGoException($"end of range ({hi}) above maximum ({max}): {expr}");
        if (lo > hi) throw new RuleGoException($"beginning of range ({lo}) beyond end of range ({hi}): {expr}");
        return (lo, hi, inc);
    }

    /// <summary>A star is the whole field; "a" alone is one value, or a to the maximum when stepped.</summary>
    private static (int Lo, int Hi) Bounds(string expr, string[] step, int min, int max, string[] names)
    {
        if (step[0] is "*" or "?") return (min, max);
        var range = step[0].Split('-');
        if (range.Length > 2) throw new RuleGoException($"too many hyphens: {expr}");
        var lo = Value(range[0], names, min);
        if (range.Length == 2) return (lo, Value(range[1], names, min));
        return (lo, step.Length == 2 ? max : lo);
    }

    private static int Value(string s, string[] names, int min)
    {
        var i = Array.IndexOf(names, s.ToLowerInvariant());
        if (i >= 0) return i + min;
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : throw new RuleGoException($"failed to parse int from {s}: strconv.Atoi: parsing \"{s}\": invalid syntax");
    }

    private static bool Has(ulong bits, int v) => (bits >> v & 1) == 1;

    /// <summary>The first activation strictly after <paramref name="after"/>, or null when none exists within five years.</summary>
    public DateTime? Next(DateTime after)
    {
        if (_every > TimeSpan.Zero) return Truncate(after) + _every;
        var t = Truncate(after).AddSeconds(1);
        var limit = t.Year + 5;
        while (t.Year <= limit)
        {
            if (Skip(t) is not { } next) return t;
            t = next;
        }
        return null;
    }

    /// <summary>The first time worth trying after a non-matching <paramref name="t"/>, skipping the whole unit that fails; null when t matches.</summary>
    private DateTime? Skip(DateTime t)
    {
        if (!Has(_month, t.Month)) return new DateTime(t.Year, t.Month, 1, 0, 0, 0, t.Kind).AddMonths(1);
        if (!DayMatches(t)) return t.Date.AddDays(1);
        if (!Has(_hour, t.Hour)) return t.Date.AddHours(t.Hour + 1);
        if (!Has(_min, t.Minute)) return t.Date.AddHours(t.Hour).AddMinutes(t.Minute + 1);
        return Has(_sec, t.Second) ? null : t.AddSeconds(1);
    }

    /// <summary>Day of month and day of week must both match when either is a star, else either may.</summary>
    private bool DayMatches(DateTime t)
    {
        var (dom, dow) = (Has(_dom, t.Day), Has(_dow, (int)t.DayOfWeek));
        return _domStar || _dowStar ? dom && dow : dom || dow;
    }

    private static DateTime Truncate(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, t.Kind);
}
