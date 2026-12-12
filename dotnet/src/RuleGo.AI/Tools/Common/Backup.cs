using System.Diagnostics;
using System.Text.RegularExpressions;
namespace RuleGo.AI.Tools.Common;

public sealed record BackupInfo([property: JsonName("path")] string Path, [property: JsonName("version")] int Version,
    [property: JsonName("mod_time")] string ModTime, [property: JsonName("size")] long Size);

/// <summary>Versioned file backups under workspace/.history (Go: common.BackupManager).</summary>
public sealed class BackupManager
{
    public const string BackupDirName = ".history";
    public static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);

    private readonly string _workspace, _backupDir;
    private readonly int _maxHistory;
    private readonly Lock _cleanupLock = new();
    private DateTime _lastCleanup;

    public TimeSpan MaxAge { get; set; }
    public TimeSpan CleanInterval { get; set; } = DefaultCleanupInterval;

    public BackupManager(string workspace, int maxHistory, TimeSpan? maxAge = null)
    {
        _workspace = workspace;
        _backupDir = Path.Combine(workspace, BackupDirName);
        _maxHistory = maxHistory;
        MaxAge = maxAge ?? TimeSpan.Zero;
    }

    private string SubDir(string relPath, string sessionId)
    {
        var dir = Path.GetDirectoryName(relPath) ?? "";
        return sessionId.Length > 0 ? Path.Combine(_backupDir, sessionId, dir) : Path.Combine(_backupDir, dir);
    }

    private string RelOf(string filePath, bool forBackup)
    {
        var rel = GoPath.Rel(_workspace, filePath);
        if (rel is not null && !rel.StartsWith("..", StringComparison.Ordinal)) return rel;
        return forBackup ? GoPath.Clean(filePath).TrimStart('/', '\\').Replace(':', '_') : rel ?? Path.GetFileName(filePath);
    }

    private static IEnumerable<(string Path, int Version, FileInfo Info)> Versions(string dir, string baseName)
    {
        if (!Directory.Exists(dir)) yield break;
        var prefix = baseName + ".v";
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles(prefix + "*"))
        {
            var digits = new string([.. f.Name[prefix.Length..].TakeWhile(char.IsAsciiDigit)]);
            if (int.TryParse(digits, out var v)) yield return (f.FullName, v, f);
        }
    }

    /// <summary>Copies the file to its next version; returns the backup path and version.</summary>
    public (string Path, int Version) Backup(string filePath, string sessionId)
    {
        var rel = RelOf(filePath, true);
        var dir = SubDir(rel, sessionId);
        Directory.CreateDirectory(dir);
        var baseName = Path.GetFileName(rel);
        var version = Versions(dir, baseName).Select(v => v.Version).DefaultIfEmpty(0).Max() + 1;
        var backupPath = Path.Combine(dir, $"{baseName}.v{version}");
        File.Copy(filePath, backupPath, true);
        if (_maxHistory > 0)
            foreach (var old in Versions(dir, baseName).OrderByDescending(v => v.Version).Skip(_maxHistory)) TryDelete(old.Path);
        MaybeCleanup();
        return (backupPath, version);
    }

    public List<BackupInfo> List(string filePath, string sessionId)
    {
        var rel = RelOf(filePath, false);
        return [.. Versions(SubDir(rel, sessionId), Path.GetFileName(rel)).OrderByDescending(v => v.Version)
            .Select(v => new BackupInfo(v.Path, v.Version, v.Info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), v.Info.Length))];
    }

    /// <summary>Restores a version atomically (temp file then rename).</summary>
    public void Restore(string filePath, int version, string sessionId)
    {
        var rel = RelOf(filePath, false);
        var backup = Path.Combine(SubDir(rel, sessionId), $"{Path.GetFileName(rel)}.v{version}");
        if (!File.Exists(backup)) throw new RuleGoException($"backup version {version} not found");
        var tmp = filePath + ".tmp";
        File.Copy(backup, tmp, true);
        File.Move(tmp, filePath, true);
    }

    private void MaybeCleanup()
    {
        if (MaxAge <= TimeSpan.Zero) return;
        lock (_cleanupLock)
        {
            if (DateTime.UtcNow - _lastCleanup < CleanInterval) return;
            _lastCleanup = DateTime.UtcNow;
        }
        _ = Task.Run(CleanupNow);
    }

    /// <summary>Deletes backups older than <see cref="MaxAge"/>; returns how many.</summary>
    public int CleanupNow()
    {
        if (MaxAge <= TimeSpan.Zero || !Directory.Exists(_backupDir)) return 0;
        var cutoff = DateTime.Now - MaxAge;
        var removed = 0;
        foreach (var f in new DirectoryInfo(_backupDir).EnumerateFiles("*", SearchOption.AllDirectories))
            if (f.Name.Contains(".v", StringComparison.Ordinal) && f.LastWriteTime < cutoff && TryDelete(f.FullName)) removed++;
        return removed;
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

public readonly record struct Diagnostic(int Severity, int Line, int Col, string Message);

/// <summary>A linter that reports diagnostics for a file after an edit.</summary>
public interface IDiagnosticProvider
{
    bool Supports(string filePath);
    List<Diagnostic> Report(string filePath);
}

public sealed record CommandProviderConfig(string Ext, string Command, string[] Args, string Dir = "", TimeSpan Timeout = default, Func<string, List<Diagnostic>>? Parse = null);

/// <summary>Runs a linter command and parses "file:line:col: message" output (Go: common.CommandDiagnosticProvider).</summary>
public sealed partial class CommandDiagnosticProvider(CommandProviderConfig cfg) : IDiagnosticProvider
{
    private readonly CommandProviderConfig _cfg = cfg with { Ext = cfg.Ext.ToLowerInvariant(), Timeout = cfg.Timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : cfg.Timeout };

    public static readonly CommandProviderConfig GoVet = new(".go", "go", ["vet", "{file}"], Parse: ParseGo);
    public static readonly CommandProviderConfig Ruff = new(".py", "ruff", ["check", "--output-format=concise", "{file}"]);
    public static readonly CommandProviderConfig Tsc = new(".ts", "tsc", ["--noEmit", "--pretty", "false", "{file}"], Parse: ParseTsc);
    public static readonly CommandProviderConfig Eslint = new(".js", "eslint", ["--format=unix", "{file}"]);
    public static readonly CommandProviderConfig Shellcheck = new(".sh", "shellcheck", ["-f", "gcc", "{file}"]);

    public bool Supports(string filePath) => _cfg.Ext.Length > 0 && Path.GetExtension(filePath).Equals(_cfg.Ext, StringComparison.OrdinalIgnoreCase);

    public List<Diagnostic> Report(string filePath)
    {
        if (!Supports(filePath) || ShellLookup.Find(_cfg.Command) is not { } exe) return [];
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = _cfg.Dir.Length > 0 ? _cfg.Dir : Path.GetDirectoryName(filePath) ?? ".",
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in _cfg.Args) psi.ArgumentList.Add(a.Replace("{file}", filePath, StringComparison.Ordinal));
        string output;
        try
        {
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var outp = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(_cfg.Timeout)) { try { p.Kill(true); } catch (InvalidOperationException) { } }
            output = err.Result.Length > 0 ? err.Result : outp.Result;
        }
        catch (System.ComponentModel.Win32Exception) { return []; }
        return (_cfg.Parse ?? ParseCommand)(output);
    }

    [GeneratedRegex(@"^(\S+\.go):(\d+)(?::(\d+))?:\s*(.*)$")] private static partial Regex GoPattern();
    [GeneratedRegex(@"^([^:\s]+):(\d+)(?::(\d+))?:\s*(.*)$")] private static partial Regex DefaultPattern();
    [GeneratedRegex(@"^(.+?)\((\d+),(\d+)\):\s*(error|warning)\s+(.*)$")] private static partial Regex TscParen();
    [GeneratedRegex(@"^([^:\s]+):(\d+):(\d+)\s*-\s*(error|warning)\s+(.*)$")] private static partial Regex TscColon();

    public static List<Diagnostic> ParseGo(string output) => ParseWith(GoPattern(), output);
    public static List<Diagnostic> ParseCommand(string output) => ParseWith(DefaultPattern(), output);

    private static List<Diagnostic> ParseWith(Regex re, string output)
    {
        var list = new List<Diagnostic>();
        foreach (var raw in output.Split('\n'))
        {
            if (re.Match(raw.Trim()) is not { Success: true } m) continue;
            var msg = m.Groups[4].Value.Trim();
            var sev = msg.StartsWith("warning", StringComparison.OrdinalIgnoreCase) ? DiagnosticReports.SeverityWarning : DiagnosticReports.SeverityError;
            list.Add(new(sev, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0, msg));
        }
        return list;
    }

    public static List<Diagnostic> ParseTsc(string output)
    {
        var list = new List<Diagnostic>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if ((TscParen().Match(line) is { Success: true } m ? m : TscColon().Match(line)) is not { Success: true } g) continue;
            list.Add(new(g.Groups[4].Value == "warning" ? DiagnosticReports.SeverityWarning : DiagnosticReports.SeverityError,
                int.Parse(g.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(g.Groups[3].Value, CultureInfo.InvariantCulture), g.Groups[5].Value.Trim()));
        }
        return list;
    }
}

/// <summary>Registered providers by extension, and the report block fed back to the agent.</summary>
public static class DiagnosticReports
{
    public const int SeverityError = 1, SeverityWarning = 2, SeverityInfo = 3, SeverityHint = 4;
    private static readonly ConcurrentDictionary<string, IDiagnosticProvider> Providers = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string ext, IDiagnosticProvider p) => Providers[ext] = p;

    public static IDiagnosticProvider? Lookup(string filePath) => Providers.GetValueOrDefault(Path.GetExtension(filePath));

    /// <summary>Only errors are reported, at most <paramref name="maxPerFile"/>; empty when there are none.</summary>
    public static string Report(string filePath, IEnumerable<Diagnostic> diags, int maxPerFile)
    {
        var errs = diags.Where(d => d.Severity == SeverityError).ToList();
        if (errs.Count == 0) return "";
        var sb = new StringBuilder($"<diagnostics file=\"{filePath}\">\n");
        foreach (var d in maxPerFile > 0 ? errs.Take(maxPerFile) : errs)
            sb.Append("ERROR [line ").Append(d.Line).Append(d.Col > 0 ? $":{d.Col}" : "").Append("] ").Append(d.Message).Append('\n');
        if (maxPerFile > 0 && errs.Count > maxPerFile) sb.Append("... and ").Append(errs.Count - maxPerFile).Append(" more\n");
        return sb.Append("</diagnostics>").ToString();
    }
}

/// <summary>Finds an executable on PATH (Go: exec.LookPath).</summary>
public static class ShellLookup
{
    public static string? Find(string name)
    {
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        var exts = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';') : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in exts)
            {
                var p = Path.Combine(dir, name + ext);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    private static readonly Lazy<bool> Rg = new(() => Find("rg") is not null);
    public static bool HasRipgrep => Rg.Value;
}
