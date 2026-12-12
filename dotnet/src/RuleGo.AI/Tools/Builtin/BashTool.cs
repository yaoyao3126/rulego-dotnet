using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Builtin;

public static class ShellTypes
{
    public const string Bash = "bash", PowerShell = "powershell", Cmd = "cmd", Sh = "sh";
}

/// <summary>Default command lists and shell per platform (Go: tool/bash/platform.go).</summary>
public sealed record PlatformConfig(List<string> DefaultAllow, List<string> DefaultDeny, List<string> DefaultDenyArgs, string ShellCommand, List<string> ShellArgs, string ShellType)
{
    private static readonly Lazy<PlatformConfig> Windows = new(WindowsConfig);

    public static PlatformConfig Current => OperatingSystem.IsWindows() ? Windows.Value : UnixConfig();

    private static readonly string[] CommonAllow =
    [
        "git", "npm", "npx", "node", "yarn", "pnpm", "bun", "deno", "go", "python", "python3", "pip", "pip3", "docker", "kubectl", "helm",
        "cargo", "rustc", "make", "cmake", "gradle", "mvn", "aws", "gcloud", "az", "terraform", "openteam", "jq", "yq", "netstat", "ping",
        "ps", "df", "du", "uname", "whoami", "hostname",
    ];

    internal static readonly string[] PowerShellArgs = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;"];

    private static PlatformConfig UnixConfig() => new(
        [.. CommonAllow, "ls", "pwd", "echo", "cat", "head", "tail", "grep", "find", "wc", "mkdir", "touch", "cp", "mv", "sed", "awk", "rm", "cd"],
        ["su", "chmod", "chown", "dd", "mkfs", "fdisk", "shutdown", "reboot"],
        ["-rf /", "-rf /*", "--no-preserve-root", "/dev/sd", "-rf /etc", "-rf /usr", "-rf /var", "-rf /home", "-rf /root", "-rf /bin", "-rf /sbin", "-rf /lib", "-rf /boot"],
        "/bin/sh", ["-c"], ShellTypes.Sh);

    private static PlatformConfig WindowsConfig()
    {
        string[] commonDeny = ["format", "diskpart", "chkdsk", "sfc", "reg", "regedit", "gpedit"];
        if (FindBash() is { } bash)
            return new([.. CommonAllow, "file", "ls", "pwd", "echo", "cat", "head", "tail", "grep", "find", "mkdir", "touch", "cp", "mv", "rm", "sed", "awk", "wc", "curl", "wget", "tar", "unzip", "cd"],
                [.. commonDeny, "powershell", "pwsh", "cmd"],
                ["-rf /", "-rf /*", "--no-preserve-root", "/dev/sd", "/s", "/q", "/f", "del /", "format /"], bash, ["-c"], ShellTypes.Bash);
        return new([.. CommonAllow, "file", "ls", "pwd", "echo", "cat", "head", "tail", "grep", "mkdir", "touch", "cp", "mv", "rm", "dir", "type", "copy", "move", "del", "rmdir", "findstr", "where", "certutil", "cd", "curl.exe", "wget.exe"],
            [.. commonDeny, "bash", "sh"],
            ["-recurse -force", "-executionpolicy", "invoke-expression", "iex", "downloadstring", "downloadfile", "/s", "/q", "/f", "del /", "format /"],
            "powershell.exe", [.. PowerShellArgs], ShellTypes.PowerShell);
    }

    private static string? FindBash()
    {
        var candidates = new List<string>();
        if (ShellLookup.Find("bash.exe") is { } onPath) candidates.Add(onPath);
        candidates.AddRange([@"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files (x86)\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe", @"D:\Program Files\Git\bin\bash.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\Local\Programs\Git\bin\bash.exe")]);
        if (ShellLookup.Find("git.exe") is { } git && Path.GetDirectoryName(git) is { } dir)
            candidates.AddRange([Path.Combine(dir, "bash.exe"), Path.Combine(Path.GetDirectoryName(dir) ?? dir, "bin", "bash.exe")]);
        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(c)) continue;
            try
            {
                using var p = Process.Start(new ProcessStartInfo(c, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
                if (p is not null && p.WaitForExit(5000) && p.ExitCode == 0) return c;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return null;
    }
}

public sealed class BashToolConfig
{
    [JsonName("workDir"), Field("工作目录", "命令执行的默认工作目录")] public string WorkDir { get; set; } = "";
    [JsonName("timeout"), Field("超时时间", "命令执行超时时间（秒）")] public int Timeout { get; set; }
    [JsonName("maxOutputSize"), Field("最大输出", "输出最大字节数，超过则截断（默认64KB）")] public int MaxOutputSize { get; set; }
    [JsonName("mode"), Field("安全模式", "安全模式：allow(只允许列表中的命令) 或 deny(允许所有，拒绝列表中的命令)")] public string Mode { get; set; } = "";
    [JsonName("allow"), Field("允许列表", "允许执行的命令列表（allow 模式生效）")] public List<string>? Allow { get; set; }
    [JsonName("deny"), Field("拒绝列表", "拒绝执行的命令列表")] public List<string>? Deny { get; set; }
    [JsonName("denyArgs"), Field("拒绝参数", "拒绝的参数模式")] public List<string>? DenyArgs { get; set; }
    [JsonName("shellPath"), Field("Shell路径", "指定使用的 Shell 路径（例如 bash.exe 的绝对路径）。如果为空，则自动检测。")] public string ShellPath { get; set; } = "";

    public static BashToolConfig Default()
    {
        var p = PlatformConfig.Current;
        return new() { Timeout = 60, MaxOutputSize = BashTool.DefaultMaxOutputSize, Mode = BashTool.ModeAllow, Allow = [.. p.DefaultAllow], Deny = [.. p.DefaultDeny], DenyArgs = [.. p.DefaultDenyArgs] };
    }
}

/// <summary>bash: runs shell commands under allow/deny lists, a timeout and output limits; output is cleaned and secrets redacted (Go: tool/bash).</summary>
public sealed partial class BashTool : IInvokableTool
{
    public const string ToolName = "bash", ModeAllow = "allow", ModeDeny = "deny";
    public const int DefaultMaxOutputSize = 64 * 1024;
    private readonly BashToolConfig _config;
    private readonly PlatformConfig _platform;

    public BashTool(BashToolConfig config)
    {
        var platform = PlatformConfig.Current;
        if (config.ShellPath.Length > 0)
        {
            var lower = config.ShellPath.ToLowerInvariant();
            platform = lower.Contains("bash", StringComparison.Ordinal) || lower.Contains("sh", StringComparison.Ordinal)
                ? platform with { ShellCommand = config.ShellPath, ShellType = ShellTypes.Bash, ShellArgs = ["-c"] }
                : lower.Contains("powershell", StringComparison.Ordinal) || lower.Contains("pwsh", StringComparison.Ordinal)
                    ? platform with { ShellCommand = config.ShellPath, ShellType = ShellTypes.PowerShell, ShellArgs = [.. PlatformConfig.PowerShellArgs] }
                    : lower.Contains("cmd", StringComparison.Ordinal)
                        ? platform with { ShellCommand = config.ShellPath, ShellType = ShellTypes.Cmd, ShellArgs = ["/c"] }
                        : platform with { ShellCommand = config.ShellPath, ShellType = ShellTypes.Sh, ShellArgs = ["-c"] };
        }
        if (config.Timeout <= 0) config.Timeout = 60;
        if (config.MaxOutputSize <= 0) config.MaxOutputSize = DefaultMaxOutputSize;
        if (config.Mode.Length == 0) config.Mode = ModeAllow;
        if (config.Allow is not { Count: > 0 }) config.Allow = [.. platform.DefaultAllow];
        config.Deny ??= [.. platform.DefaultDeny];
        config.DenyArgs ??= [.. platform.DefaultDenyArgs];
        _config = config;
        _platform = platform;
    }

    public static void RegisterDefault() =>
        ToolRegistry.RegisterTool(ToolName, $"Shell 命令执行工具 - 执行 shell 命令。平台: {GoOs}", BashToolConfig.Default(), c => new BashTool(c));

    internal static string GoOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsFreeBSD() ? "freebsd" : "linux";

    public ToolInfo Info(Context ctx)
    {
        var platformDesc = $"当前平台: {GoOs}, Shell类型: {_platform.ShellType}。" + _platform.ShellType switch
        {
            ShellTypes.Bash => "使用 Unix/Bash 风格命令: ls, cat, grep, find, cp, mv, rm, mkdir, curl -L 等。",
            ShellTypes.PowerShell => "使用 PowerShell 风格命令: dir, type, findstr, where, copy, move, del, mkdir。网络工具请用 curl.exe 而非 curl。",
            ShellTypes.Cmd => "使用 Windows CMD 风格命令: dir, type, findstr, where, copy, move, del, mkdir。",
            ShellTypes.Sh => "使用 Unix/Shell 风格命令: ls, cat, grep, find, cp, mv, rm, mkdir。",
            _ => "",
        };
        return new(ToolName, $"Shell 命令执行工具。执行 shell 命令并返回结果。{platformDesc} 超时时间: {_config.Timeout}秒。输出超过 {_config.MaxOutputSize} 字节会被截断。", ToolSchema.Obj(["command"],
            ("command", ToolSchema.Prop("string", "要执行的 shell 命令。支持管道(|)、链式(&&, ||)、重定向(>)等 shell 语法。例如: 'ls -la', 'find . -name \"*.go\" | head -20'")),
            ("args", ToolSchema.Array("命令参数列表（可选）。如果提供，将与 command 组合执行。大多数情况下直接在 command 中写完整命令即可。", new JsonObject { ["type"] = "string" })),
            ("work_dir", ToolSchema.Prop("string", "工作目录（可选）。默认使用工具配置的工作目录。")),
            ("timeout", ToolSchema.Prop("integer", $"超时时间（秒，可选）。默认使用配置值 {_config.Timeout} 秒。对于长时间运行的命令可设置更大的值。"))));
    }

    public sealed class Params
    {
        public string Command { get; set; } = "";
        public List<string>? Args { get; set; }
        [JsonPropertyName("work_dir")] public string WorkDir { get; set; } = "";
        public int Timeout { get; set; }
    }

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        Params p;
        try { p = ToolArgs.Parse<Params>(arguments); }
        catch (RuleGoException e) { throw new RuleGoException("解析参数失败: " + e.InnerException?.Message, e); }
        return await ExecuteAsync(ctx, p).ConfigureAwait(false);
    }

    /// <summary>Checks the command against deny, denyArgs and (in allow mode) allow; returns the refusal text or null.</summary>
    internal string? CheckPolicy(string fullCommand)
    {
        var commands = ExtractAllCommands(fullCommand);
        foreach (var c in commands)
            if (ContainsIgnoreCase(_config.Deny!, c)) return new ToolError(ErrorCodes.PermissionDenied, $"command '{c}' is denied").Text;
        foreach (var denied in _config.DenyArgs!)
            if (IsBlockedPatternMatch(fullCommand, denied)) return new ToolError(ErrorCodes.PermissionDenied, $"command contains denied pattern '{denied}'").Text;
        if (_config.Mode == ModeAllow)
            foreach (var c in commands)
                if (_config.Allow!.Count > 0 && !ContainsIgnoreCase(_config.Allow, c))
                    return new ToolError(ErrorCodes.PermissionDenied, $"command '{c}' not in allow list. Allowed: [{string.Join(' ', _config.Allow)}]").Text;
        return null;
    }

    private static bool ContainsIgnoreCase(List<string> list, string item) => list.Any(s => s.Equals(item, StringComparison.OrdinalIgnoreCase));

    private async Task<string> ExecuteAsync(Context ctx, Params p)
    {
        if (p.Command.Length == 0) return ToolError.InvalidParams("command cannot be empty").Text;
        var fullCommand = p.Args is { Count: > 0 } ? p.Command + " " + string.Join(' ', p.Args) : p.Command;
        if (CheckPolicy(fullCommand) is { } refused) return refused;
        var maxAllowed = TimeoutConfig.Global.Max > TimeSpan.Zero ? TimeoutConfig.Global.Max : TimeSpan.FromSeconds(300);
        var timeout = TimeSpan.FromSeconds(p.Timeout > 0 ? p.Timeout : _config.Timeout);
        if (timeout > maxAllowed) timeout = maxAllowed;

        ProcessStartInfo psi;
        if (p.Args is { Count: > 0 })
        {
            if (ShellLookup.Find(p.Command) is not { } exe) return new ToolError(ErrorCodes.FileNotFound, $"command '{p.Command}' not found: executable file not found in $PATH").Text;
            psi = new ProcessStartInfo(exe);
            foreach (var a in p.Args) psi.ArgumentList.Add(a);
        }
        else
        {
            psi = new ProcessStartInfo(_platform.ShellCommand);
            var args = new List<string>(_platform.ShellArgs);
            if (_platform.ShellType == ShellTypes.PowerShell)
            {
                var cmd = fullCommand.Replace(" && ", "; ", StringComparison.Ordinal);
                args[^1] = args[^1] + " " + cmd;
            }
            else args.Add(fullCommand);
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        var workDir = p.WorkDir.Length > 0 ? p.WorkDir : ToolContext.WorkDir(ctx) is { Length: > 0 } w ? w : _config.WorkDir;
        if (workDir.Length > 0)
        {
            workDir = GoPath.Clean(workDir);
            if (workDir.Contains("..", StringComparison.Ordinal)) return new ToolError(ErrorCodes.PathEscape, $"work_dir contains path traversal: {p.WorkDir}").Text;
            psi.WorkingDirectory = workDir;
        }
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        if (OperatingSystem.IsWindows())
        {
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["LANG"] = psi.Environment["LC_ALL"] = "en_US.UTF-8";
            if (_platform.ShellType == ShellTypes.Bash) psi.Environment["MSYSTEM"] = "UCRT64";
        }

        var sw = Stopwatch.StartNew();
        Process proc;
        try { proc = Process.Start(psi) ?? throw new RuleGoException("启动命令失败: process not started"); }
        catch (System.ComponentModel.Win32Exception e) { throw new RuleGoException($"启动命令失败: {e.Message}", e); }
        using var _ = proc;
        var stdoutTask = ReadAllAsync(proc.StandardOutput.BaseStream);
        var stderrTask = ReadAllAsync(proc.StandardError.BaseStream);
        string errorMsg = "";
        var exitCode = -1;
        using (var deadline = ctx.WithTimeout(timeout))
        {
            try
            {
                await proc.WaitForExitAsync(deadline.Context.Token).ConfigureAwait(false);
                exitCode = proc.ExitCode;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                errorMsg = deadline.Context.Err == Errors.ContextDeadlineExceeded && !ctx.IsDone ? $"命令执行超时（{Str.GoDuration(timeout)}）" : "命令执行被中断";
            }
        }
        var waitDelay = Task.Delay(TimeSpan.FromSeconds(5));
        await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), waitDelay).ConfigureAwait(false);
        var elapsed = sw.ElapsedMilliseconds;
        var rawOut = ConvertToUtf8(stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : []);
        var rawErr = ConvertToUtf8(stderrTask.IsCompletedSuccessfully ? stderrTask.Result : []);
        if (ShouldFilter(fullCommand))
        {
            rawOut = TokenPipeline.Run(rawOut);
            rawErr = TokenPipeline.Run(rawErr);
        }
        var outDir = psi.WorkingDirectory.Length > 0 ? psi.WorkingDirectory : _config.WorkDir;
        if (outDir.Length > 0) outDir = Path.Combine(outDir, ".tool-output");
        var (stdout, stdoutDump) = TruncateWithDump(rawOut, _config.MaxOutputSize, outDir);
        var (stderr, stderrDump) = TruncateWithDump(rawErr, _config.MaxOutputSize, outDir);

        var sb = new StringBuilder();
        if (psi.WorkingDirectory.Length > 0) sb.Append("Work Dir: ").Append(psi.WorkingDirectory).Append('\n');
        sb.Append("Duration: ").Append(elapsed).Append("ms\n");
        sb.Append("Exit Code: ").Append(errorMsg.Length > 0 ? -1 : exitCode).Append('\n');
        if (errorMsg.Length > 0) sb.Append("Error: ").Append(errorMsg).Append('\n');
        sb.Append("---\n");
        AppendStream(sb, "stdout", stdout, stdoutDump, Utf8Text.ByteLen(rawOut));
        AppendStream(sb, "stderr", stderr, stderrDump, Utf8Text.ByteLen(rawErr));
        return sb.ToString();
    }

    private static void AppendStream(StringBuilder sb, string name, string text, string dump, int rawSize)
    {
        if (text.Length == 0) return;
        sb.Append(name).Append(":\n").Append(text);
        if (dump.Length > 0) sb.Append($"\n[truncated, original size: {rawSize} bytes, full output dumped to: {dump}]");
        if (!text.EndsWith('\n')) sb.Append('\n');
    }

    private static async Task<byte[]> ReadAllAsync(Stream s)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static (string Text, string Dump) TruncateWithDump(string text, int maxSize, string outDir)
    {
        if (Utf8Text.ByteLen(text) <= maxSize) return (text, "");
        var tr = OutputTruncation.Truncate(text, maxBytes: maxSize, direction: TruncateDirection.HeadTail);
        if (!tr.Truncated) return (text, "");
        var dumped = "";
        if (outDir.Length > 0)
        {
            try { dumped = OutputTruncation.WriteToDir(text, outDir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return (tr.Content, dumped);
    }

    /// <summary>Decodes command output: UTF-16 by BOM or by NUL-byte pattern, else UTF-8 with replacement characters.</summary>
    internal static string ConvertToUtf8(byte[] output)
    {
        if (output.Length == 0) return "";
        if (output.Length >= 2)
        {
            if (output[0] == 0xFF && output[1] == 0xFE) return Encoding.Unicode.GetString(output, 2, output.Length - 2);
            if (output[0] == 0xFE && output[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(output, 2, output.Length - 2);
        }
        var sampleLen = Math.Min(200, output.Length);
        var (le0, be0) = CountNulls(output, 0, sampleLen);
        var (le1, be1) = CountNulls(output, 1, sampleLen);
        var threshold = sampleLen / 2 * 30 / 100;
        var (best, enc) = (0, "");
        foreach (var (score, name) in new[] { (le0, "LE0"), (be0, "BE0"), (le1, "LE1"), (be1, "BE1") })
            if (score > threshold && score >= best) (best, enc) = (score, name);
        if (enc.Length > 0)
        {
            var offset = enc[2] == '1' ? 1 : 0;
            if (output.Length > offset)
                return (enc.StartsWith("LE", StringComparison.Ordinal) ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(output, offset, output.Length - offset);
        }
        return Encoding.UTF8.GetString(output);
    }

    private static (int Le, int Be) CountNulls(byte[] data, int start, int limit)
    {
        if (start >= data.Length) return (0, 0);
        var pairs = (Math.Min(start + limit, data.Length) - start) / 2;
        int le = 0, be = 0;
        for (var i = 0; i < pairs; i++)
        {
            var b = start + i * 2;
            if (data[b + 1] == 0) le++;
            if (data[b] == 0) be++;
        }
        return (le, be);
    }

    internal static bool IsBlockedPatternMatch(string fullCommand, string blocked)
    {
        if (blocked.StartsWith('/') && blocked.Length <= 3) return AtBoundary(fullCommand, blocked, " \t\n\r;&|");
        if (blocked.Contains(' ')) return AtBoundary(fullCommand, blocked, " \t\n\r;&|\"'");
        return fullCommand.Contains(blocked, StringComparison.Ordinal);
    }

    private static bool AtBoundary(string s, string pattern, string after)
    {
        for (var idx = s.IndexOf(pattern, StringComparison.Ordinal); idx >= 0; idx = s.IndexOf(pattern, idx + 1, StringComparison.Ordinal))
        {
            var beforeOk = idx == 0 || s[idx - 1] is ' ' or '\t';
            var end = idx + pattern.Length;
            if (beforeOk && (end >= s.Length || after.Contains(s[end]))) return true;
        }
        return false;
    }

    /// <summary>The first word of every command in a shell line, split on |, ||, &amp;, &amp;&amp;, ; and newlines outside quotes and $(...).</summary>
    internal static List<string> ExtractAllCommands(string cmd)
    {
        cmd = cmd.Trim();
        foreach (var prefix in new[] { "sudo ", "su -c ", "bash -c ", "sh -c " })
        {
            if (!cmd.StartsWith(prefix, StringComparison.Ordinal)) continue;
            cmd = cmd[prefix.Length..].Trim();
            if (cmd.Length >= 2 && cmd[0] is '\'' or '"' && cmd.LastIndexOf(cmd[0]) is var end and > 0) cmd = cmd[1..end];
        }
        var commands = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        var quoteChar = '\0';
        var subshell = 0;
        void Flush()
        {
            if (current.ToString().Trim() is { Length: > 0 } s && ExtractFirstCommand(s) is { Length: > 0 } first) commands.Add(first);
            current.Clear();
        }
        for (var i = 0; i < cmd.Length; i++)
        {
            var c = cmd[i];
            if (c is '\'' or '"' && subshell == 0)
            {
                if (!inQuote) { inQuote = true; quoteChar = c; }
                else if (c == quoteChar) { inQuote = false; quoteChar = '\0'; }
                current.Append(c);
                continue;
            }
            if (c == '$' && i + 1 < cmd.Length && cmd[i + 1] == '(' && !inQuote) { subshell++; current.Append("$("); i++; continue; }
            if (c == ')' && subshell > 0 && !inQuote) { subshell--; current.Append(c); continue; }
            if (inQuote || subshell > 0) { current.Append(c); continue; }
            var sepLen = 0;
            switch (c)
            {
                case '|':
                    if (i + 1 < cmd.Length && cmd[i + 1] == '|') sepLen = 2;
                    else if (i > 0 && cmd[i - 1] == '>') { current.Append(c); continue; }
                    else sepLen = 1;
                    break;
                case '&':
                    if (i + 1 < cmd.Length && cmd[i + 1] == '&') sepLen = 2;
                    else if (IsRedirectionAmpersand(cmd, i)) { current.Append(c); continue; }
                    else sepLen = 1;
                    break;
                case ';':
                    if (i > 0 && cmd[i - 1] == '\\') { current.Append(c); continue; }
                    sepLen = 1;
                    break;
                case '\n':
                    if (i > 0 && cmd[i - 1] == '\\')
                    {
                        if (current.Length > 0 && current[^1] == '\\') current.Length--;
                        continue;
                    }
                    sepLen = 1;
                    break;
            }
            if (sepLen > 0) { Flush(); i += sepLen - 1; }
            else current.Append(c);
        }
        Flush();
        return commands;
    }

    private static bool IsRedirectionAmpersand(string cmd, int pos)
    {
        if (pos <= 0) return false;
        if (cmd[pos - 1] is '>' or '<') return true;
        return pos + 1 < cmd.Length && cmd[pos + 1] == '>' && cmd[pos - 1] != '&';
    }

    private static readonly System.Buffers.SearchValues<char> CommandEnd = System.Buffers.SearchValues.Create(" \t|&;<>()");

    internal static string ExtractFirstCommand(string cmd)
    {
        cmd = cmd.Trim();
        if (cmd.StartsWith('-') && !cmd.Contains('/') && !cmd.Contains('\\')) return "";
        if (cmd.Length > 0 && cmd[0] is '\'' or '"' && cmd.IndexOf(cmd[0], 1) is var end and > 1) cmd = cmd[1..end];
        if (cmd.AsSpan().IndexOfAny(CommandEnd) is var idx and > 0) cmd = cmd[..idx];
        if (cmd.Contains('/') || cmd.Contains('\\'))
        {
            var parts = cmd.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0) cmd = parts[^1];
        }
        if (OperatingSystem.IsWindows() && cmd.EndsWith(".exe", StringComparison.Ordinal)) cmd = cmd[..^4];
        return cmd.ToLowerInvariant();
    }

    [GeneratedRegex(@"(?:^|[\s;&|])#\s*(?:nofilter|raw)\b")]
    private static partial Regex NoFilterOptOut();

    /// <summary>A "# nofilter" or "# raw" shell comment skips the cleanup pipeline.</summary>
    internal static bool ShouldFilter(string command) => !NoFilterOptOut().IsMatch(command);
}

/// <summary>Output cleanup: progress frames, ANSI codes, secret redaction and long-line folding, rolled back if it saves nothing (Go: bash/token_pipeline.go).</summary>
public static partial class TokenPipeline
{
    private const int LonglineThreshold = 1000, LonglineKeep = 240, NeverWorseMargin = 64;

    public static string Run(string text)
    {
        if (text.Length == 0) return text;
        var output = Progress(text);
        output = Ansi(output);
        var redacted = Redact(output);
        var didRedact = redacted != output;
        output = Longline(redacted);
        return !didRedact && Utf8Text.ByteLen(output) + NeverWorseMargin >= Utf8Text.ByteLen(text) ? text : output;
    }

    internal static string Progress(string text)
    {
        if (!text.Contains('\r')) return text;
        return string.Join('\n', text.Split('\n').Select(l => l.LastIndexOf('\r') is var i and >= 0 ? l[(i + 1)..] : l));
    }

    [GeneratedRegex(@"\x1b\[[0-9;:<=>?]*[!-/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[PX^_][^\x1b]*(?:\x1b\\)|\x1b[NO].|\x1b[=>]|\x1b[()*+].")]
    private static partial Regex AnsiEscape();

    private static readonly System.Buffers.SearchValues<char> ControlChars = System.Buffers.SearchValues.Create("\b\a\v\f");

    internal static string Ansi(string text)
    {
        if (text.Contains('\x1b')) text = AnsiEscape().Replace(text, "");
        return text.AsSpan().IndexOfAny(ControlChars) < 0 ? text : new string([.. text.Where(c => c is not ('\b' or '\a' or '\v' or '\f'))]);
    }

    [GeneratedRegex(@"(?s)-----BEGIN [A-Z ]+-----.*?-----END [A-Z ]+-----")] private static partial Regex PemBlocks();
    [GeneratedRegex(@"(?s)-----BEGIN [A-Z ]+-----.*?(?:\n\s*\n|$)")] private static partial Regex PemBeginOnly();
    [GeneratedRegex(@"(?i)\b(Bearer|Token)\s+[A-Za-z0-9\-_\.=]{8,}")] private static partial Regex Bearer();
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}")] private static partial Regex Jwt();
    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")] private static partial Regex Aws();
    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{36,251}\b|github_pat_[A-Za-z0-9_]{82,}|\bgh[gd]_[A-Za-z0-9]{20,}\b")] private static partial Regex GitHub();
    [GeneratedRegex(@"\bsk-[A-Za-z0-9]{16,}\b")] private static partial Regex OpenAi();
    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_\-]{16,}\b")] private static partial Regex Anthropic();
    [GeneratedRegex(@"\bxox[abprs]-[A-Za-z0-9\-]{10,}\b")] private static partial Regex Slack();

    internal static string Redact(string text)
    {
        var o = PemBlocks().Replace(text, "<redacted pem>");
        o = PemBeginOnly().Replace(o, "<redacted pem>");
        o = Bearer().Replace(o, "$1 <redacted>");
        o = Jwt().Replace(o, "<redacted jwt>");
        o = Aws().Replace(o, "<redacted aws>");
        o = GitHub().Replace(o, "<redacted github token>");
        o = OpenAi().Replace(o, "<redacted openai key>");
        o = Anthropic().Replace(o, "<redacted anthropic key>");
        return Slack().Replace(o, "<redacted slack token>");
    }

    internal static string Longline(string text)
    {
        if (!text.Contains('\n')) return Fold(text);
        var lines = text.Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Utf8Text.ByteLen(lines[i]) <= LonglineThreshold) continue;
            lines[i] = Fold(lines[i]);
            changed = true;
        }
        return changed ? string.Join('\n', lines) : text;
    }

    private static string Fold(string line)
    {
        var len = Utf8Text.ByteLen(line);
        if (len <= LonglineThreshold) return line;
        var head = Utf8Text.Prefix(line, LonglineKeep);
        return $"{head} <elided {len - Utf8Text.ByteLen(head)} chars>";
    }
}
