using RuleGo.AI.Utils;
namespace RuleGo.AI.Tools.Builtin;

/// <summary>A skill's front matter (SKILL.md header).</summary>
public sealed record SkillFrontMatter(string Name, string Description, string Context = "", string Agent = "", string Model = "");

public sealed record SkillDoc(SkillFrontMatter FrontMatter, string Content, string BaseDirectory)
{
    public string Name => FrontMatter.Name;
}

/// <summary>Where skills come from (Go: eino skill.Backend).</summary>
public interface ISkillBackend
{
    List<SkillFrontMatter> List();
    /// <summary>The named skill; throws <see cref="RuleGoException"/> when absent.</summary>
    SkillDoc Get(string name);
}

/// <summary>Skills in "&lt;baseDir&gt;/*/SKILL.md" files with YAML front matter (Go: eino skill filesystemBackend over osBackend).</summary>
public sealed class FilesystemSkillBackend(string baseDir) : ISkillBackend
{
    public const string SkillFileName = "SKILL.md";

    public List<SkillFrontMatter> List()
    {
        try { return [.. Load().Select(s => s.FrontMatter)]; }
        catch (RuleGoException e) { throw new RuleGoException($"failed to list skills: {e.Message}", e); }
    }

    public SkillDoc Get(string name)
    {
        List<SkillDoc> skills;
        try { skills = Load(); }
        catch (RuleGoException e) { throw new RuleGoException($"failed to list skills: {e.Message}", e); }
        return skills.FirstOrDefault(s => s.Name == name) ?? throw new RuleGoException($"skill not found: {name}");
    }

    private List<SkillDoc> Load()
    {
        var dirs = Directory.Exists(baseDir) ? Directory.GetDirectories(baseDir) : [];
        Array.Sort(dirs, StringComparer.Ordinal);
        var result = new List<SkillDoc>();
        foreach (var d in dirs)
        {
            var file = Path.GetFullPath(Path.Combine(d, SkillFileName));
            if (!File.Exists(file)) continue;
            try { result.Add(LoadFile(file)); }
            catch (Exception e) when (e is RuleGoException or IOException) { throw new RuleGoException($"failed to load skill from {file}: {e.Message}", e); }
        }
        return result;
    }

    internal static SkillDoc LoadFile(string path)
    {
        var data = StripLineNumbers(File.ReadAllText(path));
        var (front, content) = ParseFrontMatter(data);
        Dict fm;
        try { fm = MiniYaml.Parse(front) as Dict ?? []; }
        catch (RuleGoException e) { throw new RuleGoException($"failed to unmarshal frontmatter: {e.Message}", e); }
        string S(string k) => fm.GetValueOrDefault(k) is { } v ? Str.ToString(v) : "";
        return new(new(S("name"), S("description"), S("context"), S("agent"), S("model")), content.Trim(), Path.GetDirectoryName(path) ?? "");
    }

    /// <summary>Drops everything up to the first tab on each line (eino reads line-numbered content).</summary>
    internal static string StripLineNumbers(string data) =>
        string.Join('\n', data.Split('\n').Select(l => l.IndexOf('\t') is var i and >= 0 ? l[(i + 1)..] : l));

    internal static (string FrontMatter, string Content) ParseFrontMatter(string data)
    {
        data = data.Trim();
        if (!data.StartsWith("---", StringComparison.Ordinal)) throw new RuleGoException("failed to parse frontmatter: file does not start with frontmatter delimiter");
        var rest = data[3..];
        var end = rest.IndexOf("\n---", StringComparison.Ordinal);
        if (end < 0) throw new RuleGoException("failed to parse frontmatter: frontmatter closing delimiter not found");
        var content = rest[(end + 4)..];
        return (rest[..end].Trim(), content.StartsWith('\n') ? content[1..] : content);
    }
}

/// <summary>Local then global skill directories; earlier directories win, disabled names are hidden, rescans when a directory changes (Go: skill.MultiBackend).</summary>
public sealed class MultiSkillBackend(IReadOnlyList<string> dirs) : ISkillBackend
{
    private readonly ConcurrentDictionary<string, (ISkillBackend Backend, ulong Fingerprint)> _cache = new();
    private volatile HashSet<string> _disabled = [];

    public void SetDisabledSkills(IEnumerable<string> names) => _disabled = [.. names];

    /// <summary>FNV-1a over every non-hidden entry's path, size and mtime.</summary>
    internal static ulong Fingerprint(string dir)
    {
        var h = 14695981039346656037UL;
        void Add(ReadOnlySpan<byte> b) { foreach (var x in b) { h ^= x; h *= 1099511628211UL; } }
        var buf = new byte[16];
        void Visit(string path, FileSystemInfo info)
        {
            Add(Encoding.UTF8.GetBytes(path));
            BitConverter.TryWriteBytes(buf.AsSpan(0, 8), info is FileInfo f ? f.Length : 4096L);
            BitConverter.TryWriteBytes(buf.AsSpan(8), (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100);
            Add(buf);
            if (info is not DirectoryInfo d || info.LinkTarget is not null) return;
            FileSystemInfo[] entries;
            try { entries = d.GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            Array.Sort(entries, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var e in entries.Where(e => !e.Name.StartsWith('.'))) Visit(Path.Combine(path, e.Name), e);
        }
        Visit(dir, new DirectoryInfo(dir));
        return h;
    }

    private List<ISkillBackend> Backends()
    {
        var list = new List<ISkillBackend>();
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            var fp = Fingerprint(dir);
            if (!_cache.TryGetValue(dir, out var c) || c.Fingerprint != fp) _cache[dir] = c = (new FilesystemSkillBackend(dir), fp);
            list.Add(c.Backend);
        }
        return list;
    }

    public List<SkillFrontMatter> List()
    {
        var seen = new HashSet<string>();
        var result = new List<SkillFrontMatter>();
        foreach (var b in Backends())
        {
            List<SkillFrontMatter> skills;
            try { skills = b.List(); }
            catch (RuleGoException) { continue; }
            foreach (var s in skills)
                if (seen.Add(s.Name) && !_disabled.Contains(s.Name)) result.Add(s);
        }
        return result;
    }

    public SkillDoc Get(string name)
    {
        if (_disabled.Contains(name)) throw new RuleGoException($"skill {name} is disabled");
        var backends = Backends();
        if (backends.Count == 0) throw new RuleGoException("no skill backends available");
        Exception? last = null;
        foreach (var b in backends)
        {
            try { return b.Get(name); }
            catch (RuleGoException e) { last = e; }
        }
        throw new RuleGoException($"skill {name} not found: {last?.Message}");
    }
}

public sealed class SkillToolConfig
{
    [JsonName("globalDirs"), Field("全局技能目录", "全局技能目录列表，所有用户共享的技能，多个目录用逗号分隔")] public List<string>? GlobalDirs { get; set; }
    [JsonName("localDirs"), Field("本地技能目录", "本地技能目录列表，当前智能体专属的技能，优先级高于全局技能")] public List<string>? LocalDirs { get; set; }
    [JsonName("disabledSkills"), Field("禁用的技能", "该智能体禁用的技能名称列表，仅对当前智能体生效")] public List<string>? DisabledSkills { get; set; }
    [JsonName("useChinese"), Field("使用中文", "是否使用中文提示")] public bool UseChinese { get; set; }
    /// <summary>Overrides the directory backends when set.</summary>
    [JsonName("-")] public ISkillBackend? Backend { get; set; }
}

/// <summary>skill: loads a skill's instructions by name; the skill list goes into the system prompt instead of the tool description (Go: tool/skill).</summary>
public sealed class SkillTool : IInvokableTool, IDynamicSkillLister
{
    public const string ToolName = "skill", DefaultSkillsPath = ".agents/skills";
    public static IReadOnlyList<string>? DefaultGlobalSkillDirs { get; set; }
    private readonly ISkillBackend _backend;
    private readonly bool _useChinese;

    public string SkillInstruction { get; }

    public SkillTool(SkillToolConfig config)
    {
        if (config.Backend is { } b) _backend = b;
        else
        {
            var dirs = new List<string>([.. config.LocalDirs ?? [], .. config.GlobalDirs ?? []]);
            if (config.GlobalDirs is not { Count: > 0 })
                dirs.AddRange(DefaultGlobalSkillDirs is { Count: > 0 } g ? g : [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultSkillsPath)]);
            var mb = new MultiSkillBackend(dirs);
            mb.SetDisabledSkills(config.DisabledSkills ?? []);
            _backend = mb;
        }
        _useChinese = config.UseChinese;
        SkillInstruction = (config.UseChinese ? SkillPrompts.SystemPromptChinese : SkillPrompts.SystemPrompt).Replace("{tool_name}", ToolName, StringComparison.Ordinal);
    }

    public static void RegisterDefault() => ToolRegistry.Default.RegisterDef(new ToolDefinition
    {
        Name = ToolName, Desc = "技能调用工具 - 调用预定义的技能文件，支持从目录加载和执行技能", Config = new SkillToolConfig(),
        Factory = m =>
        {
            var cfg = new SkillToolConfig();
            Maps.Decode(m, cfg);
            return new SkillTool(cfg);
        },
    });

    public ToolInfo Info(Context ctx) => new(ToolName, _useChinese ? SkillPrompts.ToolDescBaseChinese : SkillPrompts.ToolDescBase, ToolSchema.Obj(["skill"],
        ("skill", ToolSchema.Prop("string", _useChinese ? "技能名称（无需其他参数）。例如：\"pdf\" 或 \"xlsx\"" : "The skill name (no arguments). E.g., \"pdf\" or \"xlsx\""))));

    public Task<string> ListSkillsAsync(Context ctx) => Task.FromResult(RenderSkillList(_backend.List()));

    /// <summary>The &lt;available_skills&gt; block, or "" when there are none.</summary>
    public static string RenderSkillList(List<SkillFrontMatter> skills)
    {
        if (skills.Count == 0) return "";
        var sb = new StringBuilder("\n<available_skills>");
        foreach (var s in skills) sb.Append($"\n<skill>\n<name>\n{s.Name}\n</name>\n<description>\n{s.Description}\n</description>\n</skill>");
        return sb.Append("\n</available_skills>\n").ToString();
    }

    public Task<string> InvokeAsync(Context ctx, string arguments)
    {
        string name;
        try { name = GoJson.Parse(arguments) is Dict d && d.GetValueOrDefault("skill") is string s ? s : ""; }
        catch (RuleGoException e) { throw new RuleGoException($"failed to unmarshal arguments: {e.Message}", e); }
        SkillDoc skill;
        try { skill = _backend.Get(name); }
        catch (RuleGoException e) { throw new RuleGoException($"failed to get skill: {e.Message}", e); }
        if (skill.FrontMatter.Context is "fork" or "fork_with_context")
            throw new RuleGoException($"skill '{skill.Name}' requires context:{skill.FrontMatter.Context} but AgentHub is not configured");
        return Task.FromResult(string.Format(CultureInfo.InvariantCulture, "Launching skill: {0}\n", skill.Name) + $"Base directory for this skill: {skill.BaseDirectory}\n{skill.Content}");
    }
}
