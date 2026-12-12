using System.Diagnostics;
using System.Text.Json.Serialization;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public sealed class GlobToolConfig
{
    [JsonName("workDir"), Field("工作目录", "匹配的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("maxResults"), Field("最大结果数", "单次返回最大文件数（head_limit 默认值）")] public int MaxResults { get; set; }
    [JsonName("hardMaxLimit"), Field("硬上限", "head_limit 的硬上限")] public int HardMaxLimit { get; set; }

    public static GlobToolConfig Default() => new() { WorkDir = ".", MaxResults = 100, HardMaxLimit = 500 };
}

/// <summary>glob: finds files by pattern, newest first; ripgrep --files when installed, otherwise a .gitignore-aware walk (Go: tool/glob).</summary>
public sealed class GlobTool : IInvokableTool
{
    public const string ToolName = "glob";
    private readonly GlobToolConfig _config;
    private readonly ResolverCache _cache;

    public GlobTool(GlobToolConfig config)
    {
        var d = GlobToolConfig.Default();
        if (config.MaxResults <= 0) config.MaxResults = d.MaxResults;
        if (config.HardMaxLimit <= 0) config.HardMaxLimit = d.HardMaxLimit;
        var sec = SearchPathSecurity();
        config.WorkDir = new SecurePathResolver(config.WorkDir, sec).Workspace;
        _cache = new ResolverCache(config.WorkDir, sec);
        _config = config;
    }

    internal static PathSecurityConfig SearchPathSecurity()
    {
        var c = PathSecurityConfig.Default();
        c.AllowHiddenFiles = true;
        c.ExcludeDirs = ToolDefaults.ExcludeDirs?.ToList();
        return c;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, "Glob (Find Files) - Match files by glob pattern (ripgrep --files first, Go fallback)", GlobToolConfig.Default(), c => new GlobTool(c));

    public ToolInfo Info(Context ctx) => new(ToolName, "Find files by glob pattern (ripgrep --files first, Go fallback).", ToolSchema.Obj(["pattern"],
        ("pattern", ToolSchema.Prop("string", "Glob pattern, e.g. \"**/*.go\". Required.")),
        ("path", ToolSchema.Prop("string", "Directory to search in (default: workspace).")),
        ("head_limit", ToolSchema.Prop("integer", "Max number of files returned (default: 100, hard max: 500).")),
        ("sort_by_mtime", ToolSchema.Prop("boolean", "Sort files by modification time descending (default: true)."))));

    public sealed class Params
    {
        public string Pattern { get; set; } = "";
        public string Path { get; set; } = "";
        [JsonPropertyName("head_limit")] public int HeadLimit { get; set; }
        [JsonPropertyName("sort_by_mtime")] public bool? SortByMtime { get; set; }
    }

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var p = ToolArgs.Parse<Params>(arguments);
        if (p.Pattern.Length == 0) return ToolError.QueryEmpty().Text;
        SecurePathResolver r;
        try { r = _cache.For(ctx); }
        catch (Exception e) when (e is RuleGoException or IOException) { return ToolError.PathInvalid(e.Message).Text; }
        var searchPath = p.Path.Length > 0 ? r.Resolve(p.Path) : r.Workspace;
        if (File.Exists(searchPath)) return ToolError.PathIsDirectory(p.Path).Text;
        if (!Directory.Exists(searchPath)) return ToolError.FileNotFound(p.Path).Text;
        var headLimit = Math.Min(p.HeadLimit > 0 ? p.HeadLimit : _config.MaxResults, _config.HardMaxLimit);
        List<(string Rel, long Mtime)> entries;
        try
        {
            entries = ShellLookup.HasRipgrep ? await RipgrepFilesAsync(ctx, searchPath, p.Pattern).ConfigureAwait(false) : WalkGlob(ctx, searchPath, p.Pattern);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return new ToolError(ErrorCodes.SearchFailed, e.Message).Text; }
        if (p.SortByMtime ?? true) entries = [.. entries.OrderByDescending(e => e.Mtime)];
        return Format(entries, headLimit);
    }

    private static long Mtime(string path) => File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() : 0;

    private static async Task<List<(string, long)>> RipgrepFilesAsync(Context ctx, string searchPath, string pattern)
    {
        var lines = await ProcessLines.RunAsync("rg", ["--files", "--color=never", "-g", pattern, searchPath], ctx.Token).ConfigureAwait(false);
        return [.. lines.Where(l => l.Length > 0).Select(abs => (GoPath.ToSlash(GoPath.Rel(searchPath, abs) ?? abs), Mtime(abs)))];
    }

    private static List<(string, long)> WalkGlob(Context ctx, string searchPath, string pattern)
    {
        var doubleStar = pattern.Contains("**", StringComparison.Ordinal);
        var gitignore = GitignoreMatcher.Load(searchPath);
        var entries = new List<(string, long)>();
        try
        {
            FileWalker.Walk(searchPath, (path, info) =>
            {
                if (GoPath.Rel(searchPath, path) is not { } rel) return WalkAction.Continue;
                var relSlash = GoPath.ToSlash(rel);
                var isDir = info is DirectoryInfo;
                if (gitignore?.Ignored(relSlash, isDir) == true) return isDir ? WalkAction.SkipDir : WalkAction.Continue;
                if (isDir || !MatchGlob(pattern, relSlash, doubleStar)) return WalkAction.Continue;
                entries.Add((relSlash, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()));
                return WalkAction.Continue;
            }, ctx.Token);
        }
        catch (OperationCanceledException) { }
        return entries;
    }

    private static string Format(List<(string Rel, long Mtime)> entries, int headLimit)
    {
        var shown = entries.Take(headLimit).ToList();
        var sb = new StringBuilder($"Found {entries.Count} file(s)");
        if (entries.Count > headLimit) sb.Append($" (showing first {shown.Count}, head_limit={headLimit})");
        sb.Append("\n---\n");
        for (var i = 0; i < shown.Count; i++) sb.Append(i + 1).Append(". ").Append(shown[i].Rel).Append('\n');
        return OutputTruncation.Truncate(sb.ToString(), maxLines: OutputTruncation.DefaultMaxLines, direction: TruncateDirection.Head).Content;
    }

    internal static bool MatchGlob(string pattern, string relPath, bool doubleStar)
    {
        if (pattern is "" or "*") return true;
        if (doubleStar) return GoPath.MatchWithDoubleStar(pattern, relPath);
        if (pattern.Contains('/')) return GoPath.Match(pattern, relPath);
        return !relPath.Contains('/') && GoPath.Match(pattern, relPath);
    }
}

/// <summary>Runs a program and collects its stdout lines; cancellation kills it.</summary>
public static class ProcessLines
{
    public static async Task<List<string>> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct, string? workDir = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
        if (workDir is not null) psi.WorkingDirectory = workDir;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new IOException($"failed to start {exe}");
        using var reg = ct.Register(() => { try { proc.Kill(true); } catch (InvalidOperationException) { } });
        _ = proc.StandardError.ReadToEndAsync(ct);
        var lines = new List<string>();
        while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line) lines.Add(line);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return lines;
    }
}
