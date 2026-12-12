using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RuleGo.AI.Tools.Common;

/// <summary>Byte-length string helpers matching Go's len() and rune-safe slicing.</summary>
public static class Utf8Text
{
    public static int ByteLen(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>The longest prefix of at most <paramref name="maxBytes"/> UTF-8 bytes that does not split a character.</summary>
    public static string Prefix(string s, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        var bytes = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var w = char.IsHighSurrogate(s[i]) && i + 1 < s.Length ? 4 : s[i] < 0x80 ? 1 : s[i] < 0x800 ? 2 : 3;
            if (bytes + w > maxBytes) return s[..i];
            bytes += w;
            if (w == 4) i++;
        }
        return s;
    }

    /// <summary>The longest suffix of at most <paramref name="maxBytes"/> UTF-8 bytes.</summary>
    public static string Suffix(string s, int maxBytes)
    {
        var bytes = 0;
        for (var i = s.Length - 1; i >= 0; i--)
        {
            var w = char.IsLowSurrogate(s[i]) && i > 0 ? 4 : s[i] < 0x80 ? 1 : s[i] < 0x800 ? 2 : 3;
            if (bytes + w > maxBytes) return s[(i + 1)..];
            bytes += w;
            if (w == 4) i--;
        }
        return s;
    }

    /// <summary>Go common.TruncateString: cut at a byte limit and append "...".</summary>
    public static string Truncate(string s, int maxLen) => ByteLen(s) <= maxLen ? s : Prefix(s, maxLen) + "...";
}

public enum TruncateDirection { HeadTail, Head, Tail }

public readonly record struct TruncateResult(string Content, bool Truncated, string OutputPath = "");

/// <summary>Line and byte truncation of tool output; head plus tail when the tail looks like an error (Go: common.Truncate).</summary>
public static partial class OutputTruncation
{
    public const int DefaultMaxLines = 2000, DefaultMaxBytes = 50 * 1024, TailScanBytes = 2048;
    public const double HeadRatio = 0.7;

    [GeneratedRegex("(?i)(traceback|panic|fatal|core dumped|segfault|exit code [1-9])")]
    private static partial Regex ErrorPattern();

    public static TruncateResult Truncate(string text, int? maxLines = null, int? maxBytes = null, TruncateDirection direction = TruncateDirection.HeadTail)
    {
        var lines = text.Split('\n');
        var ml = maxLines is > 0 ? maxLines.Value : DefaultMaxLines;
        var mb = maxBytes is > 0 ? maxBytes.Value : DefaultMaxBytes;
        if (lines.Length <= ml && Utf8Text.ByteLen(text) <= mb) return new(text, false);
        return direction switch
        {
            TruncateDirection.Tail => TruncTail(lines, ml, mb),
            TruncateDirection.Head => TruncHead(lines, ml, mb),
            _ => ErrorPattern().IsMatch(Utf8Text.Suffix(text, TailScanBytes)) ? TruncHeadTail(lines, ml, mb) : TruncHead(lines, ml, mb),
        };
    }

    private static TruncateResult TruncHead(string[] lines, int maxLines, int maxBytes)
    {
        var n = Math.Min(maxLines, lines.Length);
        var head = CapBytes(string.Join('\n', lines[..n]), maxBytes);
        return new(head + $"\n\n... [{lines.Length - n} lines omitted — showing head. Use Grep to search or Read with offset to see more]", true);
    }

    private static TruncateResult TruncTail(string[] lines, int maxLines, int maxBytes)
    {
        var n = Math.Min(maxLines, lines.Length);
        var tail = CapBytes(string.Join('\n', lines[^n..]), maxBytes);
        return new($"\n... [{lines.Length - n} lines omitted — showing tail. Use Grep to search or Read with offset to see more]\n\n" + tail, true);
    }

    private static TruncateResult TruncHeadTail(string[] lines, int maxLines, int maxBytes)
    {
        var headLines = Math.Max((int)(maxLines * HeadRatio), 1);
        var tailLines = Math.Max(maxLines - headLines, 1);
        if (headLines + tailLines >= lines.Length)
        {
            headLines = lines.Length / 2;
            tailLines = lines.Length - headLines;
        }
        var headBytes = (int)(maxBytes * HeadRatio);
        var head = CapBytes(string.Join('\n', lines[..headLines]), headBytes);
        var tail = CapBytes(string.Join('\n', lines[^tailLines..]), maxBytes - headBytes);
        var omitted = lines.Length - headLines - tailLines;
        return new(head + $"\n\n... [{omitted} lines omitted — error detected in tail, showing head and tail. Use Grep to search or Read with offset to see the middle] ...\n\n" + tail, true);
    }

    private static string CapBytes(string s, int maxBytes) => Utf8Text.ByteLen(s) <= maxBytes ? s : Utf8Text.Prefix(s, maxBytes) + "... [byte-limited]";

    /// <summary>Saves the full text so the agent can fetch it later; returns the file path.</summary>
    public static string WriteToDir(string text, string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"tool-output-{DateTime.Now:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}");
        File.WriteAllText(path, text);
        return path;
    }
}

/// <summary>Compiles user regexes written in Go (RE2) syntax with a match timeout and nested-quantifier guard.</summary>
public static partial class GoRegex
{
    public const int MaxLength = 1000;
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, Regex> Cache = new();

    [GeneratedRegex(@"(\+|\*)\s*\)\s*(\+|\*)|(\+|\*)\s*(\+|\*)|\([^)]*\+\)\s*\+|\([^)]*\*\)\s*\*")]
    private static partial Regex Dangerous();

    /// <summary>RE2 to .NET: named groups (?P&lt;n&gt;) become (?&lt;n&gt;).</summary>
    public static Regex Compile(string pattern, RegexOptions options = RegexOptions.None)
    {
        try { return new Regex(pattern.Replace("(?P<", "(?<", StringComparison.Ordinal), options | RegexOptions.CultureInvariant, MatchTimeout); }
        catch (ArgumentException e) { throw new ToolError(ErrorCodes.RegexInvalid, $"compilation failed: {e.Message}"); }
    }

    /// <summary>Go common.CompileSafeRegex: length limit and catastrophic-backtracking check first.</summary>
    public static Regex CompileSafe(string pattern, int maxLength = MaxLength)
    {
        if (pattern.Length > maxLength) throw new ToolError(ErrorCodes.RegexTooLong, $"pattern exceeds {maxLength} characters");
        if (Dangerous().IsMatch(pattern)) throw new ToolError(ErrorCodes.RegexInvalid, "pattern may cause catastrophic backtracking (nested quantifiers)");
        return Compile(pattern);
    }

    public static Regex Cached(string pattern) => Cache.GetOrAdd(pattern, p => CompileSafe(p));

    public static void ClearCache() => Cache.Clear();
}

/// <summary>Per-category tool timeouts (Go: common.TimeoutConfig).</summary>
public sealed record TimeoutConfig(TimeSpan Default, TimeSpan Max, TimeSpan Read, TimeSpan Write, TimeSpan Search, TimeSpan Edit, TimeSpan Browser, TimeSpan Http)
{
    public static readonly TimeSpan NoTimeout = TimeSpan.FromTicks(-1);

    public static TimeoutConfig Defaults() => new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(8), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30));

    public static TimeoutConfig Global { get; set; } = Defaults();

    public TimeSpan Get(string category)
    {
        var t = category switch { "read" => Read, "write" => Write, "search" => Search, "edit" => Edit, "browser" => Browser, "http" => Http, _ => Default };
        return t <= TimeSpan.Zero ? Default : t;
    }

    public static void Set(string category, TimeSpan timeout) => Global = category switch
    {
        "default" => Global with { Default = timeout }, "read" => Global with { Read = timeout }, "write" => Global with { Write = timeout },
        "search" => Global with { Search = timeout }, "edit" => Global with { Edit = timeout }, "browser" => Global with { Browser = timeout },
        "http" => Global with { Http = timeout }, _ => Global,
    };

    /// <summary>Runs <paramref name="fn"/> under a deadline; a timeout becomes a TIMEOUT tool error.</summary>
    public static async Task<string> RunAsync(Context ctx, TimeSpan timeout, Func<Context, Task<string>> fn)
    {
        if (timeout <= TimeSpan.Zero) return await fn(ctx).ConfigureAwait(false);
        using var h = ctx.WithTimeout(timeout);
        var work = fn(h.Context);
        var done = await Task.WhenAny(work, Task.Delay(Timeout.Infinite, h.Context.Token)).ConfigureAwait(false);
        if (done == work) return await work.ConfigureAwait(false);
        _ = work.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        if (h.Context.Err == Errors.ContextDeadlineExceeded && !ctx.IsDone) throw new ToolError(ErrorCodes.Timeout, $"operation timed out after {Str.GoDuration(timeout)}");
        throw new OperationCanceledException(h.Context.Token);
    }
}
