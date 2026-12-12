using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public sealed class WriteToolConfig
{
    [JsonName("workDir"), Field("工作目录", "文件操作的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("maxFileSize"), Field("最大文件大小", "单次写入最大字节数，0表示不限制")] public long MaxFileSize { get; set; }

    public static WriteToolConfig Default() => new() { WorkDir = ".", MaxFileSize = 10 * 1024 * 1024 };
}

/// <summary>write: creates, overwrites or appends files atomically, then reports linter errors (Go: tool/write).</summary>
public sealed class WriteTool : IInvokableTool
{
    public const string ToolName = "write";
    private readonly WriteToolConfig _config;
    private readonly ResolverCache _cache;

    public WriteTool(WriteToolConfig config)
    {
        var sec = PathSecurity();
        config.WorkDir = new SecurePathResolver(config.WorkDir, sec).Workspace;
        _cache = new ResolverCache(config.WorkDir, sec);
        _config = config;
    }

    internal static PathSecurityConfig PathSecurity()
    {
        var c = PathSecurityConfig.Default();
        c.AllowHiddenFiles = !ToolDefaults.DenyHidden;
        c.ExcludeDirs = ToolDefaults.ExcludeDirs?.ToList();
        return c;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, "Write (Create) - Write content to files", WriteToolConfig.Default(), c => new WriteTool(c), new WriteToolConfig());

    public ToolInfo Info(Context ctx) => new(ToolName, "Write content to files. Supports create, overwrite, and append modes.", ToolSchema.Obj(["path", "content"],
        ("path", ToolSchema.Prop("string", "File path")),
        ("content", ToolSchema.Prop("string", "Content to write")),
        ("mode", ToolSchema.Prop("string", "Write mode: create (new file, fails if file already exists), overwrite (replace existing file), append (add to end). If unsure or the file may already exist, use overwrite.", "create", "overwrite", "append"))));

    public sealed class Params
    {
        public string Operation { get; set; } = "";
        public string Path { get; set; } = "";
        public string Content { get; set; } = "";
        public string Mode { get; set; } = "";
    }

    public Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var p = ToolArgs.Parse<Params>(arguments);
        if (p.Path.Length == 0) return Task.FromResult(ToolError.PathEmpty().Text);
        if (p.Content.Length == 0) return Task.FromResult(ToolError.ContentEmpty().Text);
        var size = Utf8Text.ByteLen(p.Content);
        if (_config.MaxFileSize > 0 && size > _config.MaxFileSize) return Task.FromResult(ToolError.FileTooLarge(size, _config.MaxFileSize).Text);
        SecurePathResolver r;
        try { r = _cache.For(ctx); }
        catch (Exception e) when (e is RuleGoException or IOException) { return Task.FromResult(ToolError.PathInvalid(e.Message).Text); }
        Directory.CreateDirectory(r.Workspace);
        return Task.FromResult(WriteFile(p, r));
    }

    private static string WriteFile(Params p, SecurePathResolver r)
    {
        var path = r.Resolve(p.Path);
        if (Directory.Exists(path)) return ToolError.PathIsDirectory(p.Path).Text;
        try { PathResolver.EnsureParentDir(path); }
        catch (IOException e) { throw new RuleGoException($"create directory: {e.Message}", e); }
        string content, message;
        switch (p.Mode.Length > 0 ? p.Mode : "create")
        {
            case "overwrite":
                content = p.Content;
                message = $"Overwrote {Utf8Text.ByteLen(content)} bytes to {p.Path}";
                break;
            case "append":
                var existing = File.Exists(path) ? File.ReadAllText(path) : "";
                if (existing.Length > 0 && !existing.EndsWith('\n')) existing += "\n";
                content = existing + $"\n---\nTime: {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\n---\n" + p.Content + "\n";
                message = $"Appended {Utf8Text.ByteLen(p.Content)} bytes to {p.Path}";
                break;
            default:
                if (File.Exists(path)) return ToolError.FileExists(p.Path).Text;
                content = p.Content;
                message = $"Created {p.Path} ({Utf8Text.ByteLen(content)} bytes)";
                break;
        }
        try { AtomicWrite(path, content); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"write file: {e.Message}", e); }
        return ToolResults.Success(message) + ReportDiagnostics(path);
    }

    internal static string ReportDiagnostics(string path)
    {
        if (DiagnosticReports.Lookup(path) is not { } p) return "";
        var report = DiagnosticReports.Report(path, p.Report(path), 10);
        return report.Length == 0 ? "" : "\n\nLSP errors detected in this file, please fix:\n" + report;
    }

    /// <summary>Writes a temp file in the same directory, then renames it over the target.</summary>
    internal static void AtomicWrite(string path, string content)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path) ?? ".", ".write-tmp-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            File.WriteAllBytes(tmp, Encoding.UTF8.GetBytes(content));
            File.Move(tmp, path, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
