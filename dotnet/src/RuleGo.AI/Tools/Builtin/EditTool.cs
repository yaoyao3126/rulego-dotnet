using System.Text.Json.Serialization;
using RuleGo.AI.Session;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public sealed class EditToolConfig
{
    [JsonName("workDir"), Field("工作目录", "文件操作的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("maxHistory"), Field("最大历史数", "保留的最大历史版本数")] public int MaxHistory { get; set; }

    public static EditToolConfig Default() => new() { MaxHistory = 10 };
}

/// <summary>edit: line edits, search-replace, insert and delete with versioned backups (Go: tool/edit).</summary>
public sealed class EditTool : IInvokableTool
{
    public const string ToolName = "edit";
    public const int MaxRegexLength = 1000;
    private const int ReadBeforeEditScanWindow = 20;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileLocks = new();

    private readonly EditToolConfig _config;
    private readonly ResolverCache _cache;

    public EditTool(EditToolConfig config)
    {
        if (config.MaxHistory <= 0) config.MaxHistory = EditToolConfig.Default().MaxHistory;
        var sec = WriteTool.PathSecurity();
        config.WorkDir = new SecurePathResolver(config.WorkDir, sec).Workspace;
        _cache = new ResolverCache(config.WorkDir, sec);
        _config = config;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, "Edit (Evolution) - Line-level editing, search-replace, and incremental modifications", EditToolConfig.Default(), c => new EditTool(c), new EditToolConfig());

    public ToolInfo Info(Context ctx) => new(ToolName, "Edit files with line-level editing, search-replace, insert, and delete operations. Supports backup and restore.", ToolSchema.Obj(["operation", "path"],
        ("operation", ToolSchema.Prop("string", "Operation type: line (edit line), search (search-replace), insert (insert content), delete (delete lines), restore (restore backup), list_backups (list backups)", "line", "search", "insert", "delete", "restore", "list_backups")),
        ("path", ToolSchema.Prop("string", "File path")),
        ("line_number", ToolSchema.Prop("integer", "Line number (required for line/delete operations)")),
        ("new_content", ToolSchema.Prop("string", "New content (required for line/insert operations)")),
        ("search", ToolSchema.Prop("string", "Search content (required for search operation)")),
        ("replace", ToolSchema.Prop("string", "Replace content (required for search operation)")),
        ("global", ToolSchema.Prop("boolean", "Global replace (optional for search, default: false)")),
        ("use_regex", ToolSchema.Prop("boolean", "Use regex for search (optional for search, default: false)")),
        ("insert_after", ToolSchema.Prop("string", "Insert after this content (required for insert operation)")),
        ("insert_before", ToolSchema.Prop("string", "Insert before this content (required for insert operation)")),
        ("delete_lines", ToolSchema.Array("Line numbers to delete (required for delete operation)", new JsonObject { ["type"] = "integer" })),
        ("version", ToolSchema.Prop("integer", "Backup version number (required for restore operation)"))));

    public sealed class Params
    {
        public string Operation { get; set; } = "";
        public string Path { get; set; } = "";
        [JsonPropertyName("line_number")] public int LineNumber { get; set; }
        [JsonPropertyName("new_content")] public string NewContent { get; set; } = "";
        public string Search { get; set; } = "";
        public string Replace { get; set; } = "";
        public bool Global { get; set; }
        [JsonPropertyName("use_regex")] public bool UseRegex { get; set; }
        [JsonPropertyName("insert_after")] public string InsertAfter { get; set; } = "";
        [JsonPropertyName("insert_before")] public string InsertBefore { get; set; } = "";
        [JsonPropertyName("delete_lines")] public List<int>? DeleteLines { get; set; }
        public int Version { get; set; }
    }

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var p = ToolArgs.Parse<Params>(arguments);
        if (p.Path.Length == 0) return ToolError.PathEmpty().Text;
        SecurePathResolver r;
        try { r = _cache.For(ctx); }
        catch (Exception e) when (e is RuleGoException or IOException) { return ToolError.PathInvalid(e.Message).Text; }
        var backup = new BackupManager(r.Workspace, _config.MaxHistory);
        var path = r.Resolve(p.Path);
        var sessionKey = SessionContext.SessionKeyOf(ctx) ?? "";
        SemaphoreSlim? gate = null;
        if (p.Operation != "list_backups")
        {
            gate = FileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ctx.Token).ConfigureAwait(false);
        }
        try { return Run(ctx, p, path, sessionKey, backup); }
        finally { gate?.Release(); }
    }

    private static string Run(Context ctx, Params p, string path, string sessionKey, BackupManager backup)
    {
        if (p.Operation is "line" or "search" or "insert" or "delete" && CheckReadBeforeEdit(ctx, p.Path) is { Length: > 0 } msg) return msg;
        switch (p.Operation)
        {
            case "list_backups": return ListBackups(path, p, sessionKey, backup);
            case "restore": return Restore(path, p, sessionKey, backup);
        }
        if (Directory.Exists(path)) return ToolError.PathIsDirectory(p.Path).Text;
        if (!File.Exists(path)) return ToolError.FileNotFound(p.Path).Text;
        var result = p.Operation switch
        {
            "line" => EditLine(path, p, sessionKey, backup),
            "search" => EditSearch(path, p, sessionKey, backup),
            "insert" => EditInsert(path, p, sessionKey, backup),
            "delete" => EditDelete(path, p, sessionKey, backup),
            _ => null,
        };
        return result is null ? ToolError.OperationNotSupported(p.Operation).Text : result + WriteTool.ReportDiagnostics(path);
    }

    /// <summary>Refuses a write unless a recent read call in the session touched the same path.</summary>
    internal static string CheckReadBeforeEdit(Context ctx, string targetPath)
    {
        if (targetPath.Length == 0 || SessionContext.Session(ctx) is not { Messages.Count: > 0 } sess) return "";
        var target = targetPath.Trim();
        foreach (var m in sess.Messages.Skip(Math.Max(sess.Messages.Count - ReadBeforeEditScanWindow, 0)))
            foreach (var tc in m.ToolCalls ?? [])
                if (tc.Name == "read" && ExtractReadPath(tc.Arguments) is { Length: > 0 } rp && SamePath(rp, target)) return "";
        return $"Error: READ_BEFORE_EDIT - read the file '{targetPath}' first (use the read tool with op=file) before editing it, so you can verify current content.";
    }

    private static string ExtractReadPath(string arguments) =>
        arguments.Length > 0 && GoJson.TryParse(arguments, out var v) && v is Dict d && d.GetValueOrDefault("path") is string p ? p.Trim() : "";

    private static bool SamePath(string a, string b)
    {
        a = a.Trim();
        b = b.Trim();
        return a.Length > 0 && b.Length > 0 && (a == b || GoPath.Clean(a) == GoPath.Clean(b));
    }

    private static string ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"read file: {e.Message}", e); }
    }

    private static (string Path, int Version) DoBackup(BackupManager backup, string path, string sessionKey)
    {
        try { return backup.Backup(path, sessionKey); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"create backup: {e.Message}", e); }
    }

    /// <summary>Writes through a temp file, keeping the file's dominant line ending.</summary>
    internal static void AtomicWrite(string path, string content)
    {
        var eol = "\n";
        var old = File.Exists(path) ? File.ReadAllBytes(path) : [];
        if (old.Length > 0) eol = DetectLineEnding(old);
        else if (content.Contains('\r')) eol = DetectLineEnding(Encoding.UTF8.GetBytes(content));
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, Encoding.UTF8.GetBytes(NormalizeLineEndings(content, eol)));
            File.Move(tmp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw new RuleGoException($"write file: {e.Message}", e);
        }
    }

    internal static string DetectLineEnding(byte[] content)
    {
        int crlf = 0, lf = 0;
        for (var i = 0; i < content.Length; i++)
            if (content[i] == '\n') { if (i > 0 && content[i - 1] == '\r') crlf++; else lf++; }
        return crlf > lf ? "\r\n" : "\n";
    }

    internal static string NormalizeLineEndings(string text, string target)
    {
        var unified = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return target == "\n" ? unified : unified.Replace("\n", "\r\n", StringComparison.Ordinal);
    }

    private static string EditLine(string path, Params p, string sid, BackupManager backup)
    {
        if (p.LineNumber < 1) return ToolError.LineNumberInvalid().Text;
        var lines = ReadText(path).Split('\n');
        if (p.LineNumber > lines.Length) return ToolError.LineOutOfRange(p.LineNumber, lines.Length).Text;
        var original = lines[p.LineNumber - 1];
        var (bp, v) = DoBackup(backup, path, sid);
        lines[p.LineNumber - 1] = p.NewContent;
        AtomicWrite(path, string.Join('\n', lines));
        return $"Success: Modified line {p.LineNumber} in {p.Path}\n  Before: {Utf8Text.Truncate(original, 50)}\n  After: {Utf8Text.Truncate(p.NewContent, 50)}\n  Backup: {bp} (v{v})";
    }

    internal static string LocateMatches(string content, string search, int limit)
    {
        if (search.Length == 0 || limit <= 0) return "";
        var found = new List<string>();
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length && found.Count < limit; i++)
            if (lines[i].Contains(search, StringComparison.Ordinal)) found.Add($"  line {i + 1}: {Utf8Text.Truncate(lines[i].Trim(), 100)}");
        return string.Join('\n', found);
    }

    private const string SuggestReread = " Suggestion: the file may have changed since you last read it, or the search string does not match exactly (whitespace/indentation/line-endings). Re-read the file (read op=file) to verify actual content before retrying.";

    /// <summary>Up to three lines sharing the most token bytes with the search text (score &gt;= 3).</summary>
    internal static List<string> FindClosestMatch(string content, string search)
    {
        var tokens = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim(".,;:()[]{}\"'`".ToCharArray()).ToLowerInvariant()).Where(f => Utf8Text.ByteLen(f) >= 2).ToList();
        if (tokens.Count == 0) return [];
        var cands = new List<(int Line, string Text, int Score)>();
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;
            var lower = trimmed.ToLowerInvariant();
            var score = tokens.Where(t => lower.Contains(t, StringComparison.Ordinal)).Sum(Utf8Text.ByteLen);
            if (score >= 3) cands.Add((i + 1, trimmed, score));
        }
        return [.. cands.OrderByDescending(c => c.Score).Take(3).Select(c => $"line {c.Line}: {Utf8Text.Truncate(c.Text, 2000)}")];
    }

    private static string ClosestMatchHint(string content, string search) =>
        FindClosestMatch(content, search) is { Count: > 0 } hits ? " Did you mean around:\n  " + string.Join("\n  ", hits) : "";

    private static int CountOrdinal(string s, string sub)
    {
        if (sub.Length == 0) return 0;
        int n = 0, i = 0;
        while ((i = s.IndexOf(sub, i, StringComparison.Ordinal)) >= 0) { n++; i += sub.Length; }
        return n;
    }

    private static string ReplaceFirst(string s, string search, string replacement)
    {
        var i = s.IndexOf(search, StringComparison.Ordinal);
        return i < 0 ? s : string.Concat(s.AsSpan(0, i), replacement, s.AsSpan(i + search.Length));
    }

    private static string EditSearch(string path, Params p, string sid, BackupManager backup)
    {
        if (p.Search.Length == 0) return ToolError.SearchEmpty().Text;
        if (!p.UseRegex && p.Search == p.Replace) return "Error: NO_CHANGE - search and replace are identical, nothing to change. 若无需修改请直接结束，不要做无意义替换。";
        if (p.UseRegex && p.Search.Length > MaxRegexLength) return ToolError.RegexTooLong().Text;
        var content = ReadText(path);
        var count = 0;
        if (p.UseRegex)
        {
            System.Text.RegularExpressions.Regex re;
            try { re = GoRegex.CompileSafe(p.Search); }
            catch (ToolError e) { return ToolError.RegexInvalid(e.Message).Text; }
            var matches = re.Matches(content);
            if (p.Global)
            {
                count = matches.Count;
                content = re.Replace(content, p.Replace);
            }
            else if (matches.Count > 1) return ToolError.SearchNotUnique(matches.Count).Text;
            else if (matches.Count == 1)
            {
                var m = matches[0];
                content = string.Concat(content.AsSpan(0, m.Index), p.Replace, content.AsSpan(m.Index + m.Length));
                count = 1;
            }
        }
        else if (p.Global)
        {
            count = CountOrdinal(content, p.Search);
            content = content.Replace(p.Search, p.Replace, StringComparison.Ordinal);
        }
        else
        {
            var n = CountOrdinal(content, p.Search);
            if (n > 1)
                return $"Error: SEARCH_NOT_UNIQUE - found {n} matches. Provide a longer search string to uniquely locate, or set global=true to replace all. First matches at:\n{LocateMatches(content, p.Search, 3)}";
            if (n == 1) { content = ReplaceFirst(content, p.Search, p.Replace); count = 1; }
        }
        if (count == 0)
            return $"No matches found for search string (len={Utf8Text.ByteLen(p.Search)}): {Utf8Text.Truncate(p.Search, 80)}.{SuggestReread}{ClosestMatchHint(content, p.Search)}";
        var (bp, v) = DoBackup(backup, path, sid);
        AtomicWrite(path, content);
        return $"Success: Replaced {count} occurrence(s) in {p.Path}\n  Search: {Utf8Text.Truncate(p.Search, 30)}\n  Replace: {Utf8Text.Truncate(p.Replace, 30)}\n  Backup: {bp} (v{v})";
    }

    private static string EditInsert(string path, Params p, string sid, BackupManager backup)
    {
        if (p.NewContent.Length == 0) return ToolError.ContentEmpty().Text;
        if (p.InsertAfter.Length == 0 && p.InsertBefore.Length == 0) return ToolError.InsertPosEmpty().Text;
        var content = ReadText(path);
        var (anchor, after) = p.InsertAfter.Length > 0 ? (p.InsertAfter, true) : (p.InsertBefore, false);
        var n = CountOrdinal(content, anchor);
        var field = after ? "insert_after" : "insert_before";
        if (n > 1)
            return $"Error: INSERT_ANCHOR_NOT_UNIQUE - {field} found {n} matches. Provide a longer {field} anchor to uniquely locate. First matches at:\n{LocateMatches(content, anchor, 3)}";
        if (n == 0) return $"Error: {ToolError.InsertPosNotFound().Text}.{SuggestReread}{ClosestMatchHint(content, anchor)}";
        content = ReplaceFirst(content, anchor, after ? anchor + "\n" + p.NewContent : p.NewContent + "\n" + anchor);
        var pos = (after ? "after: " : "before: ") + Utf8Text.Truncate(anchor, 30);
        var (bp, v) = DoBackup(backup, path, sid);
        AtomicWrite(path, content);
        return $"Success: Inserted content in {p.Path}\n  Position: {pos}\n  Backup: {bp} (v{v})";
    }

    private static string EditDelete(string path, Params p, string sid, BackupManager backup)
    {
        if (p.DeleteLines is not { Count: > 0 } del) return ToolError.DeleteLinesEmpty().Text;
        var lines = ReadText(path).Split('\n').ToList();
        var deleted = 0;
        foreach (var n in del.OrderDescending())
            if (n >= 1 && n <= lines.Count) { lines.RemoveAt(n - 1); deleted++; }
        if (deleted == 0) return ToolError.DeleteLinesInvalid().Text;
        var (bp, v) = DoBackup(backup, path, sid);
        AtomicWrite(path, string.Join('\n', lines));
        return $"Success: Deleted {deleted} line(s) from {p.Path}\n  Lines: [{string.Join(' ', del)}]\n  Remaining: {lines.Count} lines\n  Backup: {bp} (v{v})";
    }

    private static string ListBackups(string path, Params p, string sid, BackupManager backup)
    {
        var list = backup.List(path, sid);
        if (list.Count == 0) return $"No backups found for {p.Path}";
        var sb = new StringBuilder($"Backups for {p.Path} ({list.Count} versions):\n---\n");
        foreach (var b in list)
            sb.Append($"v{b.Version}: {b.ModTime} ({(b.Size >= 1024 ? (b.Size / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "KB" : b.Size + "B")})\n");
        return sb.ToString();
    }

    private static string Restore(string path, Params p, string sid, BackupManager backup)
    {
        if (p.Version <= 0) return ToolError.VersionInvalid().Text;
        try { backup.Restore(path, p.Version, sid); }
        catch (Exception e) when (e is RuleGoException or IOException or UnauthorizedAccessException) { return ToolError.RestoreFailed(e.Message).Text; }
        return $"Success: Restored {p.Path} to version v{p.Version}";
    }
}
