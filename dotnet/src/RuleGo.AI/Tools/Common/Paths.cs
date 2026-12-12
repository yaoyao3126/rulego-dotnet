using System.Text.RegularExpressions;
namespace RuleGo.AI.Tools.Common;

/// <summary>Per-call values the business layer injects into a tool's context (Go: common.WithWorkDir and friends).</summary>
public static class ToolContext
{
    private sealed record Key(string Name);
    private static readonly Key WorkDirKey = new("workDir"), AllowDirsKey = new("allowDirs"), AllowCrossKey = new("allowCross");

    public static Context WithWorkDir(this Context ctx, string workDir) => ctx.WithValue(WorkDirKey, workDir);
    public static string WorkDir(Context ctx) => ctx.Value(WorkDirKey) as string ?? "";
    public static Context WithAllowDirs(this Context ctx, IReadOnlyList<string> dirs) => ctx.WithValue(AllowDirsKey, dirs);
    public static IReadOnlyList<string>? AllowDirs(Context ctx) => ctx.Value(AllowDirsKey) as IReadOnlyList<string>;
    public static Context WithAllowCrossDir(this Context ctx, bool on) => ctx.WithValue(AllowCrossKey, on);
    public static bool AllowCrossDir(Context ctx) => ctx.Value(AllowCrossKey) is true;
}

/// <summary>Process-wide defaults for the file tools (Go: common.SetDefault*).</summary>
public static class ToolDefaults
{
    public const string DefaultWorkspace = "./workspace";
    public static IReadOnlyList<string>? AllowDirs { get; set; }
    public static bool AllowCrossDir { get; set; }
    public static bool DenyHidden { get; set; }
    public static IReadOnlyList<string>? ExcludeDirs { get; set; }
}

/// <summary>Go filepath helpers the tools depend on.</summary>
public static partial class GoPath
{
    public static readonly bool IsWindows = OperatingSystem.IsWindows();

    /// <summary>Go filepath.Clean: lexical cleanup, "" becomes ".".</summary>
    public static string Clean(string path)
    {
        if (path.Length == 0) return ".";
        var sep = Path.DirectorySeparatorChar;
        if (IsWindows) path = path.Replace('/', '\\');
        var root = Path.IsPathRooted(path) ? Path.GetPathRoot(path) ?? "" : "";
        var rest = path[root.Length..];
        var parts = new List<string>();
        foreach (var p in rest.Split(sep))
        {
            if (p.Length == 0 || p == ".") continue;
            if (p == ".." && parts.Count > 0 && parts[^1] != "..") { parts.RemoveAt(parts.Count - 1); continue; }
            if (p == ".." && root.Length > 0) continue;
            parts.Add(p);
        }
        var joined = string.Join(sep, parts);
        if (root.Length > 0) return root.EndsWith(sep) ? root + joined : joined.Length > 0 ? root + sep + joined : root;
        return joined.Length == 0 ? "." : joined;
    }

    public static bool IsAbs(string path) => Path.IsPathFullyQualified(path) || (!IsWindows && path.StartsWith('/'));

    public static string ToSlash(string path) => IsWindows ? path.Replace('\\', '/') : path;

    /// <summary>Go filepath.EvalSymlinks: resolves every link on the path; null when the path does not exist.</summary>
    public static string? EvalSymlinks(string path) => EvalSymlinks(path, 0);

    private static string? EvalSymlinks(string path, int depth)
    {
        if (depth > 40) return null;
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) return null;
        var root = Path.GetPathRoot(full) ?? "";
        var cur = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            FileSystemInfo fi = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (fi.LinkTarget is not { } target) continue;
            var resolved = Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(cur) ?? root, target);
            if (EvalSymlinks(resolved, depth + 1) is not { } r) return null;
            cur = r;
        }
        return Clean(cur);
    }

    /// <summary>Go filepath.Rel for absolute paths; null when no relative path exists.</summary>
    public static string? Rel(string basePath, string target)
    {
        var rel = Path.GetRelativePath(basePath, target);
        return Path.IsPathRooted(rel) ? null : rel;
    }

    public static bool IsInside(string path, string basePath)
    {
        if (basePath.Length == 0 || Rel(basePath, path) is not { } rel) return false;
        var s = ToSlash(rel);
        return s != ".." && !s.StartsWith("../", StringComparison.Ordinal);
    }

    /// <summary>Go filepath.Match: '*' and '?' never cross a separator; '[...]' classes; '\' escapes (not on Windows). A bad pattern does not match.</summary>
    public static bool Match(string pattern, string name)
    {
        while (pattern.Length > 0)
        {
            var (star, chunk, rest) = ScanChunk(pattern);
            pattern = rest;
            if (star && chunk.Length == 0) return name.IndexOf(Path.DirectorySeparatorChar) < 0;
            if (MatchChunk(chunk, name) is { } t && (t.Length == 0 || pattern.Length > 0)) { name = t; continue; }
            var found = false;
            if (star)
            {
                for (var i = 0; i < name.Length && name[i] != Path.DirectorySeparatorChar; i++)
                {
                    if (MatchChunk(chunk, name[(i + 1)..]) is not { } t2) continue;
                    if (pattern.Length == 0 && t2.Length > 0) continue;
                    name = t2;
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return name.Length == 0;
    }

    private static (bool Star, string Chunk, string Remaining) ScanChunk(string pattern)
    {
        var star = false;
        while (pattern.Length > 0 && pattern[0] == '*') { pattern = pattern[1..]; star = true; }
        var inRange = false;
        int i;
        for (i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && !IsWindows) { if (i + 1 < pattern.Length) i++; }
            else if (c == '[') inRange = true;
            else if (c == ']') inRange = false;
            else if (c == '*' && !inRange) break;
        }
        return (star, pattern[..i], pattern[i..]);
    }

    private static string? MatchChunk(string chunk, string s)
    {
        var failed = false;
        while (chunk.Length > 0)
        {
            if (!failed && s.Length == 0) failed = true;
            switch (chunk[0])
            {
                case '[':
                    var r = '\0';
                    if (!failed) { r = s[0]; s = s[1..]; }
                    chunk = chunk[1..];
                    var negated = chunk.Length > 0 && chunk[0] == '^';
                    if (negated) chunk = chunk[1..];
                    var match = false;
                    var n = 0;
                    while (true)
                    {
                        if (chunk.Length > 0 && chunk[0] == ']' && n > 0) { chunk = chunk[1..]; break; }
                        if (GetEsc(ref chunk) is not { } lo) return null;
                        var hi = lo;
                        if (chunk[0] == '-')
                        {
                            chunk = chunk[1..];
                            if (GetEsc(ref chunk) is not { } h) return null;
                            hi = h;
                        }
                        if (lo <= r && r <= hi) match = true;
                        n++;
                    }
                    if (match == negated) failed = true;
                    break;
                case '?':
                    if (!failed)
                    {
                        if (s[0] == Path.DirectorySeparatorChar) failed = true;
                        s = s[1..];
                    }
                    chunk = chunk[1..];
                    break;
                default:
                    if (chunk[0] == '\\' && !IsWindows)
                    {
                        chunk = chunk[1..];
                        if (chunk.Length == 0) return null;
                    }
                    if (!failed)
                    {
                        if (chunk[0] != s[0]) failed = true;
                        s = s[1..];
                    }
                    chunk = chunk[1..];
                    break;
            }
        }
        return failed ? null : s;
    }

    private static char? GetEsc(ref string chunk)
    {
        if (chunk.Length == 0 || chunk[0] is '-' or ']') return null;
        if (chunk[0] == '\\' && !IsWindows)
        {
            chunk = chunk[1..];
            if (chunk.Length == 0) return null;
        }
        var r = chunk[0];
        chunk = chunk[1..];
        return chunk.Length == 0 ? null : r;
    }

    /// <summary>Glob with "**" spanning any number of path segments (Go: common.MatchWithDoubleStar).</summary>
    public static bool MatchWithDoubleStar(string pattern, string relPath) =>
        MatchParts(ToSlash(pattern).Split('/'), ToSlash(relPath).Split('/'));

    private static bool MatchParts(ReadOnlySpan<string> pat, ReadOnlySpan<string> path)
    {
        if (pat.Length == 0) return path.Length == 0;
        if (path.Length == 0)
        {
            foreach (var p in pat) if (p != "**") return false;
            return true;
        }
        if (pat[0] == "**") return MatchParts(pat[1..], path) || MatchParts(pat, path[1..]);
        return Match(pat[0], path[0]) && MatchParts(pat[1..], path[1..]);
    }

    [GeneratedRegex("^/([a-zA-Z])/(.*)$")]
    private static partial Regex GitBashPath();

    /// <summary>On Windows turns "/c/x" into "C:/x".</summary>
    public static string ConvertGitBashPath(string path)
    {
        if (!IsWindows || GitBashPath().Match(path) is not { Success: true } m) return path;
        return m.Groups[1].Value.ToUpperInvariant() + ":/" + m.Groups[2].Value;
    }

    public static string ExpandHome(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]) : path;
}

/// <summary>Resolves tool paths against a workspace (Go: common.PathResolver).</summary>
public sealed class PathResolver
{
    public string Workspace { get; }

    public PathResolver(string workspace) => Workspace = NormalizeWorkspace(workspace);

    public static string NormalizeWorkspace(string workspace)
    {
        if (workspace.Length == 0) workspace = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ToolDefaults.DefaultWorkspace);
        return GoPath.Clean(Path.GetFullPath(GoPath.ExpandHome(workspace)));
    }

    public string Resolve(string path)
    {
        path = path.Trim().TrimEnd('\\');
        path = GoPath.Clean(GoPath.ConvertGitBashPath(GoPath.ExpandHome(path)));
        return GoPath.IsAbs(path) ? path : GoPath.Clean(Path.Combine(Workspace, path));
    }

    /// <summary>Creates the parent directory, failing when a path component is a file.</summary>
    public static void EnsureParentDir(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return;
        for (var cur = parent; !string.IsNullOrEmpty(cur); cur = Path.GetDirectoryName(cur))
        {
            if (File.Exists(cur)) throw new IOException($"cannot create file: \"{cur}\" is a file, not a directory");
            if (Directory.Exists(cur)) break;
        }
        Directory.CreateDirectory(parent);
    }
}

public sealed class PathSecurityConfig
{
    [JsonName("allowHiddenFiles")] public bool AllowHiddenFiles { get; set; }
    [JsonName("allowCrossDir")] public bool AllowCrossDir { get; set; }
    [JsonName("excludeDirs")] public List<string>? ExcludeDirs { get; set; }
    [JsonName("maxPathLength")] public int MaxPathLength { get; set; }
    [JsonName("allowDirs")] public List<string>? AllowDirs { get; set; }

    public static PathSecurityConfig Default() => new()
    {
        ExcludeDirs = [".git", ".svn", ".hg", "node_modules", "vendor", "__pycache__", ".idea", ".vscode"],
        MaxPathLength = 4096,
    };

    public PathSecurityConfig Clone() => new()
    {
        AllowHiddenFiles = AllowHiddenFiles, AllowCrossDir = AllowCrossDir, ExcludeDirs = ExcludeDirs is null ? null : [.. ExcludeDirs],
        MaxPathLength = MaxPathLength, AllowDirs = AllowDirs is null ? null : [.. AllowDirs],
    };
}

/// <summary>Resolves paths and rejects escapes, hidden parts and excluded directories (Go: common.SecurePathResolver).</summary>
public sealed class SecurePathResolver
{
    private readonly PathResolver _resolver;
    private readonly PathSecurityConfig _config;
    private readonly List<string> _allowedDirs = [];

    public string Workspace { get; }

    public SecurePathResolver(string workDir, PathSecurityConfig config)
    {
        _resolver = new PathResolver(workDir);
        _config = config;
        Workspace = GoPath.EvalSymlinks(_resolver.Workspace) ?? _resolver.Workspace;
        foreach (var d in config.AllowDirs ?? [])
        {
            if (d.Length == 0) continue;
            var c = GoPath.Clean(d);
            _allowedDirs.Add(GoPath.EvalSymlinks(c) ?? c);
        }
    }

    /// <summary>The checked absolute path; throws <see cref="ToolError"/> when the path is not allowed.</summary>
    public string Resolve(string path)
    {
        if (path.Length > _config.MaxPathLength) throw new ToolError(ErrorCodes.PathInvalid, $"path too long (max {_config.MaxPathLength})");
        var resolved = _resolver.Resolve(path);
        if (resolved.StartsWith(@"\\", StringComparison.Ordinal) || resolved.StartsWith("//", StringComparison.Ordinal))
            throw new ToolError(ErrorCodes.PathEscape, "UNC paths not allowed");
        if (GoPath.EvalSymlinks(resolved) is { } real) resolved = real;
        else if (Path.GetDirectoryName(resolved) is { } dir && GoPath.EvalSymlinks(dir) is { } realDir) resolved = Path.Combine(realDir, Path.GetFileName(resolved));
        CheckTraversal(resolved);
        if (!_config.AllowHiddenFiles) CheckParts(resolved, p => p.StartsWith('.') ? $"access to hidden files/directories not allowed: {p}" : null);
        foreach (var excluded in _config.ExcludeDirs ?? [])
            CheckParts(resolved, p => p == excluded ? $"access to '{excluded}' directory not allowed" : null);
        return resolved;
    }

    private void CheckTraversal(string resolved)
    {
        if (_config.AllowCrossDir || GoPath.IsInside(resolved, Workspace) || _allowedDirs.Any(d => GoPath.IsInside(resolved, d))) return;
        throw new ToolError(ErrorCodes.PathEscape, "path escapes allowed directory");
    }

    private string EffectiveBase(string resolved) =>
        GoPath.IsInside(resolved, Workspace) ? Workspace : _allowedDirs.FirstOrDefault(d => GoPath.IsInside(resolved, d)) ?? Workspace;

    private void CheckParts(string resolved, Func<string, string?> check)
    {
        if (GoPath.Rel(EffectiveBase(resolved), resolved) is not { } rel) return;
        foreach (var part in GoPath.ToSlash(rel).Split('/'))
        {
            if (part is "." or "..") continue;
            if (check(part) is { } error) throw new ToolError(ErrorCodes.PathInvalid, error);
        }
    }
}

/// <summary>Resolvers per injected workDir/allowDirs, built once each (Go: common.ResolverCache).</summary>
public sealed class ResolverCache(string workDir, PathSecurityConfig sec)
{
    private readonly ConcurrentDictionary<string, SecurePathResolver> _byKey = new();

    public SecurePathResolver Default { get; } = new(workDir, sec);

    public SecurePathResolver Get(string workDir) =>
        workDir.Length == 0 ? Default : _byKey.GetOrAdd(workDir, d => new SecurePathResolver(d, sec));

    public SecurePathResolver Get(string workDir, IReadOnlyList<string>? allowDirs, bool allowCross)
    {
        if ((allowDirs is null || allowDirs.Count == 0) && !allowCross && !sec.AllowCrossDir && (sec.AllowDirs is null || sec.AllowDirs.Count == 0))
            return Get(workDir);
        var key = GoJson.Serialize(new Dict { ["Wd"] = workDir, ["Dirs"] = allowDirs?.ToList<object?>(), ["Cross"] = allowCross });
        return _byKey.GetOrAdd(key, _ =>
        {
            var c = sec.Clone();
            c.AllowDirs = allowDirs?.ToList();
            c.AllowCrossDir = allowCross;
            return new SecurePathResolver(workDir.Length == 0 ? Default.Workspace : workDir, c);
        });
    }

    /// <summary>The resolver for the context's injected workDir, allowDirs and cross-dir switch.</summary>
    public SecurePathResolver For(Context ctx) => Get(ToolContext.WorkDir(ctx), ToolContext.AllowDirs(ctx), ToolContext.AllowCrossDir(ctx));
}

/// <summary>.gitignore matching: negation, dir-only, anchored and "**" patterns (Go: common.GitignoreMatcher).</summary>
public sealed class GitignoreMatcher
{
    private readonly List<(Regex Re, bool Negate, bool DirOnly)> _patterns = [];

    public static GitignoreMatcher? Load(string baseDir)
    {
        try
        {
            var m = Compile(File.ReadAllText(Path.Combine(baseDir, ".gitignore")).Split('\n'));
            return m._patterns.Count == 0 ? null : m;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static GitignoreMatcher Compile(params string[] lines)
    {
        var m = new GitignoreMatcher();
        foreach (var line in lines)
            if (ToPattern(line) is { } p) m._patterns.Add(p);
        return m;
    }

    private static (Regex, bool, bool)? ToPattern(string line)
    {
        line = line.TrimEnd('\r').Trim(' ');
        if (line.Length == 0 || line.StartsWith('#')) return null;
        var negate = line.StartsWith('!');
        if (negate) line = line[1..];
        if (line.StartsWith(@"\#", StringComparison.Ordinal) || line.StartsWith(@"\!", StringComparison.Ordinal)) line = line[1..];
        var dirOnly = line.EndsWith('/');
        if (dirOnly) line = line[..^1];
        var leadingSlash = line.StartsWith('/');
        if (leadingSlash) line = line[1..];
        var leadingAny = line.StartsWith("**/", StringComparison.Ordinal);
        var anchored = leadingSlash || (line.Contains('/') && !leadingAny);
        if (leadingAny) line = line[3..];
        var s = Regex.Escape(line.Replace("**", "\x01").Replace("*", "\x00").Replace("?", "\x02"))
            .Replace("\x01", ".*").Replace("\x00", "[^/]*").Replace("\x02", "[^/]");
        var expr = (anchored ? "^" : "^(|.*/)") + s + "(/.*)?$";
        try { return (new Regex(expr, RegexOptions.CultureInvariant), negate, dirOnly); }
        catch (ArgumentException) { return null; }
    }

    public bool Ignored(string relPath, bool isDir)
    {
        relPath = GoPath.ToSlash(relPath);
        var ignored = false;
        foreach (var (re, negate, dirOnly) in _patterns)
        {
            if (dirOnly && !isDir) continue;
            if (re.IsMatch(relPath)) ignored = !negate;
        }
        return ignored;
    }
}

public enum WalkAction { Continue, SkipDir, Stop }

/// <summary>Go filepath.Walk: lexical order, symlinked directories are not followed.</summary>
public static class FileWalker
{
    public static void Walk(string root, Func<string, FileSystemInfo, WalkAction> visit, CancellationToken ct = default)
    {
        FileSystemInfo info = Directory.Exists(root) ? new DirectoryInfo(root) : new FileInfo(root);
        if (!info.Exists) return;
        Visit(root, info, visit, ct);
    }

    private static bool Visit(string path, FileSystemInfo info, Func<string, FileSystemInfo, WalkAction> visit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var action = visit(path, info);
        if (action == WalkAction.Stop) return false;
        if (action == WalkAction.SkipDir || info is not DirectoryInfo dir || info.LinkTarget is not null) return true;
        FileSystemInfo[] entries;
        try { entries = dir.GetFileSystemInfos(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        Array.Sort(entries, (a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var e in entries)
            if (!Visit(Path.Combine(path, e.Name), e, visit, ct)) return false;
        return true;
    }

    public static bool IsDir(FileSystemInfo info) => info is DirectoryInfo && info.LinkTarget is null;
}

/// <summary>Parses tool arguments like Go's json.Unmarshal into a struct (case-insensitive names, unknown fields ignored).</summary>
public static class ToolArgs
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static T Parse<T>(string json) where T : new()
    {
        try { return JsonSerializer.Deserialize<T>(json, Options) ?? new T(); }
        catch (JsonException e) { throw new RuleGoException($"parse params: {e.Message}", e); }
    }
}
