namespace RuleGo.Server;

public sealed class ChainMeta
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public bool Root { get; set; }
    public bool Disabled { get; set; }
    public string UpdateTime { get; set; } = "";
}

public sealed class ChainIndex { public Dictionary<string, ChainMeta> Rules { get; set; } = []; }

public sealed record Page<T>([property: JsonName("total")] int Total, [property: JsonName("page")] int PageNo, [property: JsonName("size")] int Size, List<T> Items);

public static class Page
{
    /// <summary>Slices safely: out-of-range pages are empty, page 0 means everything.</summary>
    public static Page<T> Of<T>(IReadOnlyCollection<T> all, int page, int size) =>
        new(all.Count, page, size, [.. page <= 0 ? all : all.Skip((int)Math.Min((long)(page - 1) * Math.Max(0, size), int.MaxValue)).Take(Math.Max(0, size))]);
}

/// <summary>Rule chains (or chain-based components) as one JSON file each plus an index.</summary>
public sealed class ChainStore
{
    private readonly Lock _lock = new();
    private readonly string _dir;
    private readonly ChainIndex _index;

    public ChainStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        _index = LoadIndex();
    }

    private string IndexPath => Path.Combine(_dir, "index");
    private string FileOf(string id) => Path.Combine(_dir, Names.Require(id) + ".json");

    private ChainIndex LoadIndex()
    {
        try { return GoJson.Deserialize<ChainIndex>(File.ReadAllBytes(IndexPath)); }
        catch (Exception e) when (e is IOException or RuleGoException) { }
        var index = new ChainIndex();
        foreach (var id in Ids())
        {
            try { index.Rules[id] = Meta(id, GoJson.Deserialize<RuleChain>(File.ReadAllBytes(FileOf(id)))); }
            catch (Exception e) when (e is IOException or RuleGoException) { }
        }
        return index;
    }

    private static ChainMeta Meta(string id, RuleChain c) => new()
    {
        Name = c.Info.Name, Id = id, Root = c.Info.Root, Disabled = c.Info.Disabled, UpdateTime = Str.ToString(c.Info.GetAdditionalInfo("updateTime")),
    };

    public IEnumerable<string> Ids() => Directory.EnumerateFiles(_dir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal);

    public string? Get(string id) { try { return File.ReadAllText(FileOf(id)); } catch (IOException) { return null; } }

    public void Save(string id, string dsl)
    {
        var chain = GoJson.Deserialize<RuleChain>(dsl);
        lock (_lock)
        {
            AtomicWrite(FileOf(id), GoJson.Serialize(GoJsonOrdered.Parse(dsl), indent: true));
            _index.Rules[id] = Meta(id, chain);
            AtomicWrite(IndexPath, GoJson.Serialize(_index));
        }
    }

    public void Save(string id, RuleChain chain)
    {
        lock (_lock)
        {
            AtomicWrite(FileOf(id), GoJson.Serialize(chain, indent: true));
            _index.Rules[id] = Meta(id, chain);
            AtomicWrite(IndexPath, GoJson.Serialize(_index));
        }
    }

    /// <summary>Readers never see a half-written file.</summary>
    internal static void AtomicWrite(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    public void Delete(string id)
    {
        lock (_lock)
        {
            File.Delete(FileOf(id));
            if (_index.Rules.Remove(id)) AtomicWrite(IndexPath, GoJson.Serialize(_index));
        }
    }

    public Page<RuleChain> List(string keywords, bool? root, bool? disabled, int size, int page)
    {
        List<ChainMeta> metas;
        lock (_lock) metas = [.. _index.Rules.Values];
        var list = metas.Where(m => Matches(m, keywords, root, disabled)).Select(Load).OfType<RuleChain>();
        return Page.Of<RuleChain>([.. list.OrderByDescending(c => Str.ToString(c.Info.GetAdditionalInfo("updateTime")), StringComparer.Ordinal)], page, size);
    }

    /// <summary>Root and disabled filter when given; keywords match the name or the id.</summary>
    private static bool Matches(ChainMeta m, string keywords, bool? root, bool? disabled)
    {
        if (root is { } r && m.Root != r) return false;
        if (disabled is { } d && m.Disabled != d) return false;
        return keywords.Length == 0 || m.Name.Contains(keywords, StringComparison.Ordinal) || m.Id.Contains(keywords, StringComparison.Ordinal);
    }

    /// <summary>The stored chain, or null when its id is invalid, its file is gone or it does not parse.</summary>
    private RuleChain? Load(ChainMeta m)
    {
        try { return Names.IsValid(m.Id) && Get(m.Id) is { } dsl ? GoJson.Deserialize<RuleChain>(dsl) : null; }
        catch (RuleGoException) { return null; }
    }
}

/// <summary>Stored DSL keeps unknown fields by re-indenting the parsed tree rather than a typed copy.</summary>
internal static class GoJsonOrdered { public static object? Parse(string json) => GoJson.Parse(json); }

public sealed class SettingStore(string path)
{
    public const string LatestChainId = "latestChainId", MainChainId = "mainChainId";
    private readonly Lock _lock = new();
    private readonly IniFile _ini = File.Exists(path) ? IniFile.Load(path) : new();
    public string Get(string key) { lock (_lock) return _ini.Section("").GetValueOrDefault(key, ""); }
    public void Save(string key, string value) { lock (_lock) { _ini.Section("")[key] = value; _ini.Save(path); } }
}

/// <summary>Run snapshots, one file per run under runs/{chainId}.</summary>
public sealed class RunLogStore(string dir)
{
    private static long _sequence;
    private string ChainDir(string chainId) => Path.Combine(dir, Names.Require(chainId, "chainId"));

    public void Save(string chainId, RuleChainRunSnapshot s)
    {
        var folder = ChainDir(chainId);
        Directory.CreateDirectory(folder);
        s.Id = $"{DateTime.Now:yyyyMMddHHmmssfff}{Interlocked.Increment(ref _sequence) % 1000:000}_{(Names.IsValid(s.Id) ? s.Id : Guid.NewGuid().ToString())}";
        ChainStore.AtomicWrite(Path.Combine(folder, s.Id), GoJson.Serialize(s));
    }

    public Page<object?> List(string chainId, int page, int size)
    {
        var root = chainId.Length == 0 ? dir : ChainDir(chainId);
        if (!Directory.Exists(root)) return new(0, page, size, []);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList();
        var p = Page.Of<string>(files, page, size);
        return new(p.Total, page, size, [.. p.Items.Select(f => GoJson.Parse(File.ReadAllBytes(f)))]);
    }

    public object? Get(string chainId, string id)
    {
        try { return GoJson.Parse(File.ReadAllBytes(Path.Combine(ChainDir(chainId), Names.Require(id)))); }
        catch (IOException) { return null; }
    }

    public void Delete(string chainId, string id)
    {
        if (id.Length > 0) { File.Delete(Path.Combine(ChainDir(chainId), Names.Require(id))); return; }
        if (Directory.Exists(ChainDir(chainId))) Directory.Delete(ChainDir(chainId), true);
    }
}

/// <summary>Shared connection definitions, split into "node" and "endpoint".</summary>
public sealed class SharedNodeStore(string dir)
{
    public const string Node = "node", Endpoint = "endpoint";
    public static readonly string[] Kinds = [Node, Endpoint];
    private string Folder(string kind)
    {
        if (!Kinds.Contains(kind)) throw new RuleGoException($"node type {kind} is not supported");
        var f = Path.Combine(dir, kind);
        Directory.CreateDirectory(f);
        return f;
    }
    private string FileOf(string kind, string id) => Path.Combine(Folder(kind), Names.Require(id) + ".json");
    public IEnumerable<string> All(string kind) => Directory.EnumerateFiles(Folder(kind), "*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText);
    public string Get(string kind, string id)
    {
        try { return File.ReadAllText(FileOf(kind, id)); } catch (IOException) { throw new RuleGoException($"shared node not found: {id}"); }
    }
    public void Upsert(string kind, string body)
    {
        var def = GoJson.Deserialize<RuleNode>(body);
        ChainStore.AtomicWrite(FileOf(kind, def.Id), GoJson.Serialize(GoJson.Parse(body), indent: true));
    }
    public void Delete(string kind, string id) { Get(kind, id); File.Delete(FileOf(kind, id)); }
    public Page<object?> List(string kind, string keywords, int page, int size) => Page.Of<object?>([.. All(kind).Select(GoJson.Parse).Where(o =>
        keywords.Length == 0 || (o is Dict d && (Str.ToString(d.GetValueOrDefault("name")).Contains(keywords, StringComparison.Ordinal) || Str.ToString(d.GetValueOrDefault("id")).Contains(keywords, StringComparison.Ordinal))))], page, size);
}

public sealed record DebugData(long Ts, string NodeId, string FlowType, RuleMsg Msg, string RelationType, string Err);
public sealed record DebugPage(int PageSize, int Current, int Total, List<DebugData>? Items);

/// <summary>The most recent debug events of each node, in memory.</summary>
public sealed class DebugDataStore(int maxPerNode)
{
    private readonly int _max = maxPerNode > 0 ? maxPerNode : 60;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Queue<DebugData>>> _data = new();

    public void Add(string chainId, string nodeId, DebugData d)
    {
        var q = _data.GetOrAdd(chainId, _ => new()).GetOrAdd(nodeId, _ => new());
        lock (q) { if (q.Count >= _max) q.Dequeue(); q.Enqueue(d); }
    }

    public DebugPage GetPage(string chainId, string nodeId, int size, int current)
    {
        if (!_data.TryGetValue(chainId, out var nodes) || !nodes.TryGetValue(nodeId, out var q)) return new(0, 0, 0, null);
        List<DebugData> all;
        lock (q) all = [.. q];
        if (size <= 0) size = all.Count;
        current = Math.Max(1, current);
        return new(size, current, all.Count, [.. all.AsEnumerable().Reverse().OrderByDescending(d => d.Ts).Skip((int)Math.Min((long)(current - 1) * size, int.MaxValue)).Take(size)]);
    }

    public void Clear(string chainId) => _data.TryRemove(chainId, out _);
}
