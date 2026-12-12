using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public sealed class GrepToolConfig
{
    [JsonName("workDir"), Field("工作目录", "搜索的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("maxResults"), Field("最大结果数", "单次返回最大匹配数（head_limit 默认值）")] public int MaxResults { get; set; }
    [JsonName("hardMaxLimit"), Field("硬上限", "head_limit 的硬上限，超过会被截断")] public int HardMaxLimit { get; set; }

    public static GrepToolConfig Default() => new() { WorkDir = ".", MaxResults = 100, HardMaxLimit = 500 };
}

/// <summary>grep: regex search across files; ripgrep when installed, otherwise a .gitignore-aware walk (Go: tool/grep).</summary>
public sealed class GrepTool : IInvokableTool
{
    public const string ToolName = "grep";
    private const int MaxLineLength = 2000;
    private readonly GrepToolConfig _config;
    private readonly ResolverCache _cache;

    public GrepTool(GrepToolConfig config)
    {
        var d = GrepToolConfig.Default();
        if (config.MaxResults <= 0) config.MaxResults = d.MaxResults;
        if (config.HardMaxLimit <= 0) config.HardMaxLimit = d.HardMaxLimit;
        var sec = GlobTool.SearchPathSecurity();
        config.WorkDir = new SecurePathResolver(config.WorkDir, sec).Workspace;
        _cache = new ResolverCache(config.WorkDir, sec);
        _config = config;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, "Grep (Search) - Lexical search across files (ripgrep-first, Go fallback)", GrepToolConfig.Default(), c => new GrepTool(c));

    public ToolInfo Info(Context ctx) => new(ToolName, "Lexical search across files (ripgrep-first with Go fallback).", ToolSchema.Obj(["pattern"],
        ("pattern", ToolSchema.Prop("string", "Regular expression pattern (ripgrep syntax). Required.")),
        ("path", ToolSchema.Prop("string", "Directory or file to search (default: workspace).")),
        ("include", ToolSchema.Prop("string", "File glob to include, e.g. \"*.go\" or \"*.{ts,tsx}\".")),
        ("exclude", ToolSchema.Prop("string", "File glob to exclude, e.g. \"vendor/**\".")),
        ("output_mode", ToolSchema.Prop("string", "Output mode: content (lines+numbers, default), files_with_matches (paths only), count (match count per file).", "content", "files_with_matches", "count")),
        ("-A", ToolSchema.Prop("integer", "Lines of context after each match (like grep -A).")),
        ("-B", ToolSchema.Prop("integer", "Lines of context before each match (like grep -B).")),
        ("-C", ToolSchema.Prop("integer", "Lines of context around each match (like grep -C). Overrides -A/-B if set.")),
        ("head_limit", ToolSchema.Prop("integer", "Max number of result lines/files (default: 100, hard max: 500).")),
        ("sort_by_mtime", ToolSchema.Prop("boolean", "Sort matched files by modification time descending (default: true)."))));

    public sealed class Params
    {
        public string Pattern { get; set; } = "";
        public string Path { get; set; } = "";
        public string Include { get; set; } = "";
        public string Exclude { get; set; } = "";
        [JsonPropertyName("output_mode")] public string OutputMode { get; set; } = "";
        [JsonPropertyName("-A")] public int ContextAfter { get; set; }
        [JsonPropertyName("-B")] public int ContextBefore { get; set; }
        [JsonPropertyName("-C")] public int Context { get; set; }
        [JsonPropertyName("head_limit")] public int HeadLimit { get; set; }
        [JsonPropertyName("sort_by_mtime")] public bool? SortByMtime { get; set; }
    }

    private sealed class FileMatch(string rel, long mtime)
    {
        public string Rel { get; } = rel;
        public long Mtime { get; } = mtime;
        public List<string> Lines { get; set; } = [];
        public List<int> Matched { get; } = [];
    }

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var p = ToolArgs.Parse<Params>(arguments);
        if (p.Pattern.Length == 0) return ToolError.QueryEmpty().Text;
        if (p.Pattern.Length > 1000) return ToolError.RegexTooLong().Text;
        Regex re;
        try { re = GoRegex.Compile(p.Pattern); }
        catch (ToolError e) { return ToolError.RegexInvalid(e.Detail).Text; }
        var mode = p.OutputMode is "files_with_matches" or "count" ? p.OutputMode : "content";
        var (before, after) = p.Context > 0 ? (p.Context, p.Context) : (p.ContextBefore, p.ContextAfter);
        var headLimit = Math.Min(p.HeadLimit > 0 ? p.HeadLimit : _config.MaxResults, _config.HardMaxLimit);
        SecurePathResolver r;
        try { r = _cache.For(ctx); }
        catch (Exception e) when (e is RuleGoException or IOException) { return ToolError.PathInvalid(e.Message).Text; }
        var searchPath = p.Path.Length > 0 ? r.Resolve(p.Path) : r.Workspace;
        var isDir = Directory.Exists(searchPath);
        if (!isDir && !File.Exists(searchPath)) return ToolError.FileNotFound(p.Path).Text;
        List<FileMatch> matches;
        try
        {
            matches = ShellLookup.HasRipgrep && isDir
                ? await RipgrepAsync(ctx, searchPath, p.Pattern, p.Include, p.Exclude, mode == "content").ConfigureAwait(false)
                : WalkGrep(ctx, searchPath, re, p.Include, p.Exclude);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return new ToolError(ErrorCodes.SearchFailed, e.Message).Text; }
        if (p.SortByMtime ?? true) matches = [.. matches.OrderByDescending(m => m.Mtime)];
        return Format(matches, mode, before, after, headLimit);
    }

    private static long Mtime(string path) => File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() : 0;

    private static async Task<List<FileMatch>> RipgrepAsync(Context ctx, string searchPath, string pattern, string include, string exclude, bool needLines)
    {
        var args = new List<string> { "--line-number", "--color=never", "--no-heading", "-e", pattern };
        if (include.Length > 0) args.AddRange(["-g", include]);
        if (exclude.Length > 0) args.AddRange(["-g", "!" + exclude]);
        args.Add(searchPath);
        var byFile = new Dictionary<string, FileMatch>();
        var order = new List<string>();
        foreach (var line in await ProcessLines.RunAsync("rg", args, ctx.Token).ConfigureAwait(false))
        {
            if (SplitRipgrepLine(line) is not var (abs, lineNo)) continue;
            if (!byFile.TryGetValue(abs, out var fm))
            {
                byFile[abs] = fm = new FileMatch(GoPath.ToSlash(GoPath.Rel(searchPath, abs) ?? abs), Mtime(abs));
                order.Add(abs);
            }
            fm.Matched.Add(lineNo);
        }
        foreach (var abs in order.Where(_ => needLines)) byFile[abs].Lines = ReadLines(abs);
        return [.. order.Select(a => byFile[a])];
    }

    private static List<string> ReadLines(string path)
    {
        try { return [.. File.ReadLines(path)]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>"path:line:text", split from the right so paths may contain colons.</summary>
    internal static (string Path, int Line)? SplitRipgrepLine(string line)
    {
        var i2 = line.LastIndexOf(':');
        if (i2 < 0) return null;
        var rest = line[..i2];
        var i1 = rest.LastIndexOf(':');
        if (i1 < 0) return null;
        var num = rest[(i1 + 1)..];
        if (!num.All(char.IsAsciiDigit)) return null;
        return (rest[..i1], num.Length == 0 ? 0 : int.Parse(num, CultureInfo.InvariantCulture));
    }

    private static List<FileMatch> WalkGrep(Context ctx, string searchPath, Regex re, string include, string exclude)
    {
        var incStar = include.Contains("**", StringComparison.Ordinal);
        var excStar = exclude.Contains("**", StringComparison.Ordinal);
        var gitignore = GitignoreMatcher.Load(searchPath);
        var result = new List<FileMatch>();
        WalkAction Visit(string path, FileSystemInfo info)
        {
            if (GoPath.Rel(searchPath, path) is not { } rel) return WalkAction.Continue;
            var relSlash = GoPath.ToSlash(rel);
            var isDir = info is DirectoryInfo;
            if (gitignore?.Ignored(relSlash, isDir) == true) return isDir ? WalkAction.SkipDir : WalkAction.Continue;
            if (isDir || (include.Length > 0 && !MatchGlob(include, relSlash, incStar)) || (exclude.Length > 0 && MatchGlob(exclude, relSlash, excStar))) return WalkAction.Continue;
            try
            {
                using var f = File.OpenRead(path);
                var head = new byte[1024];
                var n = f.Read(head, 0, head.Length);
                if (head.AsSpan(0, n).IndexOf((byte)0) >= 0) return WalkAction.Continue;
                f.Seek(0, SeekOrigin.Begin);
                using var reader = new StreamReader(f);
                var fm = new FileMatch(relSlash, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
                while (reader.ReadLine() is { } line)
                {
                    fm.Lines.Add(line);
                    if (re.IsMatch(line)) fm.Matched.Add(fm.Lines.Count);
                }
                if (fm.Matched.Count > 0) result.Add(fm);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return WalkAction.Continue;
        }
        try { FileWalker.Walk(searchPath, Visit, ctx.Token); }
        catch (OperationCanceledException) { }
        return result;
    }

    private static string Format(List<FileMatch> matches, string mode, int before, int after, int headLimit)
    {
        var totalMatches = matches.Sum(m => m.Matched.Count);
        if (totalMatches == 0) return "No matches found.\n";
        var sb = new StringBuilder($"Found {totalMatches} match(es) in {matches.Count} file(s)");
        var truncated = false;
        if (mode == "content")
        {
            var used = 0;
            foreach (var m in matches)
            {
                if (used >= headLimit) { truncated = true; break; }
                sb.Append('\n').Append(m.Rel).Append(":\n");
                foreach (var lineNo in m.Matched)
                {
                    if (used >= headLimit) { truncated = true; break; }
                    WriteMatchWithContext(sb, m.Lines, lineNo, before, after);
                    used++;
                }
            }
        }
        else
        {
            truncated = matches.Count > headLimit;
            var i = 0;
            foreach (var m in matches.Take(headLimit))
                sb.Append(mode == "count" ? $"\n{++i}. {m.Rel}: {m.Matched.Count}" : $"\n{++i}. {m.Rel} ({m.Matched.Count} match(es))");
        }
        if (truncated) sb.Append($"\n... (results limited, head_limit={headLimit})");
        sb.Append('\n');
        return OutputTruncation.Truncate(sb.ToString(), maxLines: OutputTruncation.DefaultMaxLines, direction: TruncateDirection.Head).Content;
    }

    private static void WriteMatchWithContext(StringBuilder w, List<string> lines, int lineNo, int before, int after)
    {
        var end = Math.Min(lineNo + after, lines.Count);
        for (var i = Math.Max(lineNo - before, 1); i <= end; i++)
        {
            var text = lines[i - 1];
            if (Utf8Text.ByteLen(text) > MaxLineLength) text = Utf8Text.Prefix(text, MaxLineLength) + "... [line-truncated]";
            w.Append(i == lineNo ? "> " : "  ").Append("Line ").Append(i).Append(": ").Append(text).Append('\n');
        }
        if (before > 0 || after > 0) w.Append("---\n");
    }

    internal static bool MatchGlob(string pattern, string relPath, bool doubleStar)
    {
        if (pattern is "" or "*") return true;
        if (doubleStar) return GoPath.MatchWithDoubleStar(pattern, relPath);
        return GoPath.Match(pattern, pattern.Contains('/') ? relPath : Path.GetFileName(relPath) is { Length: > 0 } b ? b : relPath);
    }
}
