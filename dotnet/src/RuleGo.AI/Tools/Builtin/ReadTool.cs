using System.Text.Json.Serialization;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public sealed class ReadToolConfig
{
    [JsonName("workDir"), Field("工作目录", "文件操作的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("maxReadLines"), Field("最大读取行数", "单次读取最大行数")] public int MaxReadLines { get; set; }
    [JsonName("maxSearchResults"), Field("最大搜索结果数", "搜索内容时返回的最大匹配文件数")] public int MaxSearchResults { get; set; }

    public static ReadToolConfig Default() => new() { WorkDir = ".", MaxReadLines = 1000, MaxSearchResults = 30 };
}

/// <summary>read: reads files with line numbers, searches content and lists directories (Go: tool/read).</summary>
public sealed class ReadTool : IInvokableTool
{
    public const string ToolName = "read";
    private const long MaxFullReadSize = 10 * 1024 * 1024;
    private const int BinarySampleSize = 4 * 1024;
    private const double BinaryNonPrintRatio = 0.3;

    internal static readonly HashSet<string> BinaryExtensions = new(StringComparer.Ordinal)
    {
        ".zip", ".tar", ".gz", ".tgz", ".bz2", ".7z", ".rar", ".exe", ".dll", ".so", ".dylib", ".a", ".lib", ".class", ".jar", ".wasm", ".pyc", ".pyo",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tiff", ".tif", ".svgz", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".odt", ".ods", ".odp", ".mp3", ".mp4", ".avi", ".mov", ".mkv", ".flv", ".wav", ".flac", ".ogg", ".sqlite", ".db", ".mdb",
        ".eot", ".ttf", ".otf", ".woff", ".woff2",
    };

    private readonly ReadToolConfig _config;
    private readonly ResolverCache _cache;

    public ReadTool(ReadToolConfig config)
    {
        var d = ReadToolConfig.Default();
        if (config.MaxReadLines <= 0) config.MaxReadLines = d.MaxReadLines;
        if (config.MaxSearchResults <= 0) config.MaxSearchResults = d.MaxSearchResults;
        var sec = PathSecurity();
        config.WorkDir = new SecurePathResolver(config.WorkDir, sec).Workspace;
        _cache = new ResolverCache(config.WorkDir, sec);
        _config = config;
    }

    private static PathSecurityConfig PathSecurity()
    {
        var c = PathSecurityConfig.Default();
        c.AllowHiddenFiles = true;
        c.ExcludeDirs = ToolDefaults.ExcludeDirs?.ToList();
        return c;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, "Read (Perception) - Read files, search content, list directories", ReadToolConfig.Default(), c => new ReadTool(c));

    public ToolInfo Info(Context ctx) => new(ToolName, "Read files, search content, and list directories.", ToolSchema.Obj(
        ("operation", ToolSchema.Prop("string", "Omit or use 'read' to read a file ('file' is an alias); 'search' to search content, 'list' to list a directory.", "read", "file", "search", "list")),
        ("path", ToolSchema.Prop("string", "File or directory path")),
        ("query", ToolSchema.Prop("string", "Search keyword (required for search operation)")),
        ("pattern", ToolSchema.Prop("string", "File glob pattern for search (optional, default: * matching all files)")),
        ("line_from", ToolSchema.Prop("integer", "Start line number (optional for file operation)")),
        ("line_to", ToolSchema.Prop("integer", "End line number (optional for file operation)")),
        ("use_regex", ToolSchema.Prop("boolean", "Treat query as a regex (optional for search, default: false = literal substring)")),
        ("context_after", ToolSchema.Prop("integer", "Lines of context after each match (optional for search, like grep -A)")),
        ("context_before", ToolSchema.Prop("integer", "Lines of context before each match (optional for search, like grep -B)")),
        ("context", ToolSchema.Prop("integer", "Lines of context around each match (optional for search, like grep -C). Overrides context_before/context_after if set.")),
        ("output_mode", ToolSchema.Prop("string", "Search output mode: content (lines+numbers, default), files_with_matches (paths only), count (match count per file)", "content", "files_with_matches", "count")),
        ("head_limit", ToolSchema.Prop("integer", "Max number of result lines/files for search (optional, default: 30)"))));

    public sealed class Params
    {
        public string Operation { get; set; } = "";
        public string Path { get; set; } = "";
        public string Query { get; set; } = "";
        public string Pattern { get; set; } = "";
        [JsonPropertyName("line_from")] public int LineFrom { get; set; }
        [JsonPropertyName("line_to")] public int LineTo { get; set; }
        [JsonPropertyName("use_regex")] public bool UseRegex { get; set; }
        [JsonPropertyName("context_after")] public int ContextAfter { get; set; }
        [JsonPropertyName("context_before")] public int ContextBefore { get; set; }
        public int Context { get; set; }
        [JsonPropertyName("output_mode")] public string OutputMode { get; set; } = "";
        [JsonPropertyName("head_limit")] public int HeadLimit { get; set; }
    }

    public Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var p = ToolArgs.Parse<Params>(arguments);
        SecurePathResolver r;
        try { r = _cache.For(ctx); }
        catch (Exception e) when (e is RuleGoException or IOException) { return Task.FromResult(ToolError.PathInvalid(e.Message).Text); }
        if (p.Operation.Length == 0) p.Operation = p.Query.Length > 0 ? "search" : "file";
        return Task.FromResult(p.Operation switch
        {
            "file" or "read" => ReadFile(p, r),
            "search" => Search(ctx, p, r),
            "list" => List(p, r),
            _ => ToolError.OperationNotSupported(p.Operation).Text,
        });
    }

    private string ReadFile(Params p, SecurePathResolver r)
    {
        if (p.Path.Length == 0) return ToolError.PathEmpty().Text;
        var path = r.Resolve(p.Path);
        if (Directory.Exists(path)) return List(new Params { Path = p.Path }, r);
        if (!File.Exists(path)) return ToolError.FileNotFound(p.Path).Text;
        if (IsBinaryFile(path))
            return $"File: {p.Path}\n---\nThis looks like a binary file (image/archive/executable/etc). The read tool does not decode binary content into text. Use a dedicated tool or extract text first.";
        if (p.LineFrom > 0 || p.LineTo > 0) return ReadRange(path, p.Path, p.LineFrom, p.LineTo);
        if (new FileInfo(path).Length > MaxFullReadSize) return ReadRange(path, p.Path, 1, 0);
        var content = File.ReadAllText(path);
        var total = content.Split('\n').Length;
        var tr = OutputTruncation.Truncate(content, maxLines: _config.MaxReadLines, direction: TruncateDirection.Head);
        var body = tr.Content.Split('\n');
        var sb = new StringBuilder(tr.Truncated ? $"File: {p.Path} (showing first {body.Length} of {total} lines)\n" : $"File: {p.Path} ({total} lines)\n");
        sb.Append("---\n");
        for (var i = 0; i < body.Length; i++) sb.Append(i + 1).Append(": ").Append(body[i]).Append('\n');
        return sb.ToString();
    }

    private string ReadRange(string path, string display, int from, int to)
    {
        if (from < 1) from = 1;
        var selected = new List<string>();
        var total = 0;
        using (var reader = new StreamReader(path))
        {
            while (reader.ReadLine() is { } line)
            {
                total++;
                if (total < from || (to > 0 && total > to) || selected.Count >= _config.MaxReadLines) continue;
                selected.Add(line);
            }
        }
        var actualTo = from + selected.Count - 1;
        if (to > 0 && actualTo > to) actualTo = to;
        var sb = new StringBuilder($"File: {display} (lines {from}-{actualTo} of {total})\n---\n");
        for (var i = 0; i < selected.Count; i++) sb.Append(from + i).Append(": ").Append(selected[i]).Append('\n');
        return sb.ToString();
    }

    private string Search(Context ctx, Params p, SecurePathResolver r)
    {
        var query = p.Query;
        if (query.Length == 0) return ToolError.QueryEmpty().Text;
        Func<string, bool> matches;
        if (p.UseRegex)
        {
            if (query.Length > 1000) return ToolError.RegexTooLong().Text;
            System.Text.RegularExpressions.Regex re;
            try { re = GoRegex.Compile(query); }
            catch (ToolError e) { return ToolError.RegexInvalid(e.Detail).Text; }
            matches = re.IsMatch;
        }
        else
        {
            var needle = query.ToLowerInvariant();
            matches = l => l.ToLowerInvariant().Contains(needle, StringComparison.Ordinal);
        }
        var pattern = p.Pattern.Length > 0 ? p.Pattern : "*";
        var (before, after) = p.Context > 0 ? (p.Context, p.Context) : (p.ContextBefore, p.ContextAfter);
        var mode = p.OutputMode.Length > 0 ? p.OutputMode : "content";
        var headLimit = p.HeadLimit > 0 ? p.HeadLimit : _config.MaxSearchResults > 0 ? _config.MaxSearchResults : 30;
        var searchDir = p.Path.Length > 0 ? r.Resolve(p.Path) : r.Workspace;
        var hits = new List<(string Rel, List<int> Matches, string[] Lines)>();
        int shown = 0, matchTotal = 0, fileTotal = 0;
        var truncated = false;
        var doubleStar = pattern.Contains("**", StringComparison.Ordinal);
        try
        {
            FileWalker.Walk(searchDir, (path, info) =>
            {
                if (info is DirectoryInfo || !IsWithinResolved(path, searchDir) || !MatchPattern(pattern, path, searchDir, doubleStar) || IsBinaryFile(path)) return WalkAction.Continue;
                string content;
                try { content = ReadLimited(path, 100000); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return WalkAction.Continue; }
                var lines = content.Split('\n');
                var matched = new List<int>();
                for (var i = 0; i < lines.Length; i++) if (matches(lines[i])) matched.Add(i + 1);
                if (matched.Count == 0) return WalkAction.Continue;
                matchTotal += matched.Count;
                fileTotal++;
                var rel = GoPath.Rel(r.Workspace, path) ?? path;
                if (mode == "content")
                {
                    if (shown >= headLimit) { truncated = true; return WalkAction.Continue; }
                    var remaining = headLimit - shown;
                    if (remaining < matched.Count) { matched = matched[..remaining]; truncated = true; }
                    shown += matched.Count;
                }
                else if (hits.Count >= headLimit) { truncated = true; return WalkAction.Continue; }
                hits.Add((rel, matched, lines));
                return WalkAction.Continue;
            }, ctx.Token);
        }
        catch (OperationCanceledException) { }
        var sb = new StringBuilder($"Found {matchTotal} match(es) for '{query}' in {fileTotal} file(s)");
        if (truncated) sb.Append($" (results limited, head_limit={headLimit})");
        sb.Append("\n---\n");
        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            switch (mode)
            {
                case "files_with_matches": sb.Append($"{i + 1}. {h.Rel} ({h.Matches.Count} match(es))\n"); break;
                case "count": sb.Append($"{i + 1}. {h.Rel}: {h.Matches.Count}\n"); break;
                default:
                    sb.Append(h.Rel).Append(":\n");
                    WriteMatchesMerged(sb, h.Lines, h.Matches, before, after);
                    break;
            }
        }
        return sb.ToString();
    }

    internal static void WriteMatchesMerged(StringBuilder w, string[] lines, List<int> matches, int before, int after)
    {
        if (matches.Count == 0) return;
        var set = matches.ToHashSet();
        var spans = new List<(int Start, int End)>();
        foreach (var m in matches.Order())
        {
            var start = Math.Max(m - before, 1);
            var end = Math.Min(m + after, lines.Length);
            if (spans.Count > 0 && start <= spans[^1].End + 1)
            {
                if (end > spans[^1].End) spans[^1] = (spans[^1].Start, end);
                continue;
            }
            spans.Add((start, end));
        }
        foreach (var (start, end) in spans)
        {
            for (var i = start; i <= end; i++) w.Append(set.Contains(i) ? "> " : "  ").Append("Line ").Append(i).Append(": ").Append(lines[i - 1]).Append('\n');
            if (before > 0 || after > 0) w.Append("---\n");
        }
    }

    internal static string ReadLimited(string path, int maxBytes)
    {
        using var f = File.OpenRead(path);
        var buf = new byte[maxBytes <= 0 ? 100000 : maxBytes];
        var n = f.Read(buf, 0, buf.Length);
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    public static bool IsBinaryFile(string path)
    {
        if (BinaryExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) return true;
        try
        {
            using var f = File.OpenRead(path);
            var sample = new byte[BinarySampleSize];
            var n = f.Read(sample, 0, sample.Length);
            return n > 0 && IsBinaryBytes(sample.AsSpan(0, n));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A NUL byte, or more than 30% control characters and invalid UTF-8 bytes.</summary>
    public static bool IsBinaryBytes(ReadOnlySpan<byte> b)
    {
        if (b.Length == 0) return false;
        if (b.IndexOf((byte)0) >= 0) return true;
        var nonPrint = 0;
        for (var i = 0; i < b.Length;)
        {
            var c = b[i];
            if (c is (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f') { i++; continue; }
            if (c < 0x20) { nonPrint++; i++; continue; }
            if (c >= 0x7f)
            {
                var size = RuneSize(b[i..]);
                if (size == 0) { nonPrint++; i++; continue; }
                i += size;
                continue;
            }
            i++;
        }
        return (double)nonPrint / b.Length > BinaryNonPrintRatio;
    }

    /// <summary>Length of a valid UTF-8 sequence at the start, or 0 when invalid (0x7f counts as one byte).</summary>
    private static int RuneSize(ReadOnlySpan<byte> b)
    {
        static bool Cont(ReadOnlySpan<byte> s, int n) { for (var k = 1; k < n; k++) if (s.Length <= k || (s[k] & 0xC0) != 0x80) return false; return true; }
        var c0 = b[0];
        return c0 switch
        {
            < 0x80 => 1,
            < 0xC2 => 0,
            < 0xE0 => Cont(b, 2) ? 2 : 0,
            < 0xF0 => Cont(b, 3) ? 3 : 0,
            < 0xF5 => Cont(b, 4) ? 4 : 0,
            _ => 0,
        };
    }

    private static bool IsWithinResolved(string path, string baseDir)
    {
        if (GoPath.EvalSymlinks(path) is not { } real) return false;
        var realBase = GoPath.EvalSymlinks(baseDir) ?? baseDir;
        real = GoPath.Clean(real);
        realBase = GoPath.Clean(realBase);
        return real == realBase || real.StartsWith(realBase + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool MatchPattern(string pattern, string path, string searchDir, bool doubleStar)
    {
        if (pattern == "*") return true;
        if (GoPath.Rel(searchDir, path) is not { } rel) return false;
        return doubleStar ? GoPath.MatchWithDoubleStar(pattern, rel) : GoPath.Match(pattern, Path.GetFileName(path));
    }

    private static string List(Params p, SecurePathResolver r)
    {
        var path = p.Path.Length > 0 ? r.Resolve(p.Path) : r.Workspace;
        FileSystemInfo[] entries;
        try { entries = new DirectoryInfo(path).GetFileSystemInfos(); }
        catch (DirectoryNotFoundException) { return $"Error: directory not found: {p.Path} (resolved: {path})"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"Error: read directory: {e.Message} (path: {path})"; }
        Array.Sort(entries, (a, b) => string.CompareOrdinal(a.Name, b.Name));
        var sb = new StringBuilder($"Directory: {p.Path} ({entries.Length} items)\n---\n");
        foreach (var e in entries)
        {
            var size = e is FileInfo fi ? fi.Length : 4096;
            sb.Append($"[{(e is DirectoryInfo ? "d" : " ")}] {FormatSize(size)}  {e.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}  {e.Name}\n");
        }
        return sb.ToString();
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + "G",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1L << 10 => (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "K",
        _ => bytes + "B",
    };
}
