using RuleGo.Components.Action;
namespace RuleGo.Server;

public sealed class ServerLogger(string file = "") : ILogger
{
    private readonly Lock _lock = new();
    private readonly TextWriter _out = file.Length == 0 ? Console.Out : new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
    public void Log(LogLevel level, string message)
    {
        if (level < LogLevel.Info) return;
        lock (_lock) _out.WriteLine($"{DateTime.Now:yyyy/MM/dd HH:mm:ss} [{level.ToString().ToUpperInvariant()}] {message}");
    }
}

/// <summary>One user's isolated rule chains, components, settings and engines.</summary>
public sealed class Workspace : IDisposable
{
    private sealed record Observer(string ChainId, Action<string> Send);

    private readonly ServerConfig _config;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Observer> _observers = new();

    public string Username { get; }
    public string Directory { get; }
    public RuleEnginePool Pool { get; } = new();
    public RuleConfig RuleConfig { get; }
    public ChainStore Rules { get; }
    public ChainStore Components { get; }
    public SettingStore Settings { get; }
    public RunLogStore RunLogs { get; }
    public SharedNodeStore SharedNodes { get; }
    public DebugDataStore DebugData { get; }
    public McpToolset? Mcp { get; }

    public Workspace(ServerConfig config, ILogger logger, NodePool nodePool, string username)
    {
        (_config, _logger, Username) = (config, logger, Names.Require(username, "username"));
        Directory = Path.Combine(config.DataDir, "workflows", username);
        Rules = new(Path.Combine(Directory, "rules"));
        Components = new(Path.Combine(Directory, "components"));
        Settings = new(Path.Combine(Directory, "settings.ini"));
        RunLogs = new(Path.Combine(Directory, "runs"));
        SharedNodes = new(Path.Combine(Directory, "sharenodes"));
        DebugData = new(config.MaxNodeLogSize);
        RuleConfig = RuleEngine.NewConfig(c =>
        {
            c.Pool = new WorkerPool();
            c.Logger = logger;
            c.ComponentsRegistry = new CustomComponentRegistry(RuleComponentRegistry.Default, new RuleComponentRegistry());
            c.NodePool = nodePool;
            c.EndpointEnabled = config.EndpointEnabled;
            c.SecretKey = config.SecretKey;
            if (config.ScriptMaxExecutionTime > 0) c.ScriptMaxExecutionTime = TimeSpan.FromMilliseconds(config.ScriptMaxExecutionTime);
            foreach (var (k, v) in config.Global) c.Properties[k] = v;
            c.Properties["load_lua_libs"] = config.LoadLuaLibs;
            c.Properties[ExecCommandNode.KeyWhitelist] = config.CmdWhiteList;
            c.Properties[ExecCommandNode.KeyWorkDir] = config.DataDir;
            c.OnDebug = OnDebug;
        });
        LoadScripts(Path.Combine(config.DataDir, "js"));
        LoadSharedNodes(nodePool);
        LoadComponents();
        if (config.Mcp.Enable)
        {
            Mcp = new(config.Mcp, this);
            if (config.Mcp.LoadChainsAsTool) Pool.Callbacks = Mcp.Callbacks();
        }
        LoadRules();
        Mcp?.LoadTools();
    }

    private void OnDebug(string chainId, string flowType, string nodeId, RuleMsg msg, string relationType, Exception? err)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_config.Debug) _logger.Info($"chainId={chainId},flowType={flowType},nodeId={nodeId},data={msg.GetData()},err={err?.Message}");
        DebugData.Add(chainId, nodeId, new(now, nodeId, flowType, msg, relationType, err?.Message ?? ""));
        string? json = null;
        foreach (var o in _observers.Values)
            if (o.ChainId == chainId)
                o.Send(json ??= GoJson.Serialize(new Dict { ["chainId"] = chainId, ["flowType"] = flowType, ["nodeId"] = nodeId, ["relationType"] = relationType, ["err"] = err?.Message ?? "", ["msg"] = msg, ["ts"] = now }));
    }

    public void AddDebugObserver(string chainId, string clientId, Action<string> send) => _observers[clientId] = new(chainId, send);
    public void RemoveDebugObserver(string clientId) => _observers.TryRemove(clientId, out _);

    private void LoadScripts(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        foreach (var f in System.IO.Directory.EnumerateFiles(dir, "*.js").Order(StringComparer.Ordinal))
        {
            var script = new Script(ScriptTypes.Js, File.ReadAllText(f));
            try
            {
                // Compile in isolation so one broken file cannot stop every script node from initializing.
                var probe = new RuleConfig();
                probe.RegisterUdf(Path.GetFileName(f), script);
                _ = new JsEngine(probe, "");
                RuleConfig.RegisterUdf(Path.GetFileName(f), script);
            }
            catch (RuleGoException e) { _logger.Error($"Compile js file={f} err={e.Message}"); }
        }
    }

    private void LoadSharedNodes(NodePool pool)
    {
        foreach (var kind in SharedNodeStore.Kinds)
            foreach (var json in SharedNodes.All(kind))
            {
                try { if (kind == SharedNodeStore.Node) pool.NewFromRuleNode(GoJson.Deserialize<RuleNode>(json)); else pool.NewFromEndpoint(GoJson.Deserialize<EndpointDsl>(json)); }
                catch (Exception e) { _logger.Error($"load share node error: {e.Message}"); }
            }
    }

    private void LoadComponents()
    {
        foreach (var id in Components.Ids())
        {
            try { RuleConfig.ComponentsRegistry!.Register(new DynamicNode(id, Components.Get(id)!)); }
            catch (RuleGoException e) { _logger.Error($"load component id={id} error: {e.Message}"); }
        }
    }

    private void LoadRules()
    {
        var count = 0;
        foreach (var id in Rules.Ids())
        {
            try { Pool.New(id, Rules.Get(id)!, Options.WithConfig(RuleConfig)); count++; }
            catch (Exception e) when (ReferenceEquals(e, Errors.EngineDisabled)) { }
            catch (Exception e) { _logger.Error($"load rule chain id:{id} error: {e.Message}"); }
        }
        _logger.Info($"{Username} number of rule chains loaded :{count}");
    }

    private void FillInfo(RuleChain def)
    {
        var now = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var info = def.Info.AdditionalInfo ??= [];
        info["username"] = Username;
        info.TryAdd("createTime", now);
        info["updateTime"] = now;
    }

    public string? GetLatest() => Settings.Get(SettingStore.LatestChainId) is { Length: > 0 } id ? Rules.Get(id) : null;

    /// <summary>Stores the chain, then deploys it. A chain that fails to deploy stays stored with the error attached.</summary>
    public void SaveAndLoad(string chainId, string dsl)
    {
        Names.Require(chainId);
        var def = GoJson.Deserialize<RuleChain>(dsl);
        FillInfo(def);
        Rules.Save(chainId, def);
        Settings.Save(SettingStore.LatestChainId, chainId);
        if (def.Info.Disabled) Undeploy(chainId); else Deploy(chainId);
    }

    private RuleChain Definition(string chainId) => GoJson.Deserialize<RuleChain>(Rules.Get(chainId) ?? throw new RuleGoException($"rule chain not found: {chainId}"));

    public void Deploy(string chainId)
    {
        var def = Definition(chainId);
        def.Info.Disabled = false;
        def.Info.AdditionalInfo?.Remove("message");
        try
        {
            var dsl = GoJson.Serialize(def);
            if (Pool.Get(chainId) is { } e) e.ReloadSelf(dsl); else Pool.New(chainId, dsl, Options.WithConfig(RuleConfig));
        }
        catch (Exception e)
        {
            def.Info.PutAdditionalInfo("message", e.Message);
            throw;
        }
        finally { Rules.Save(chainId, def); }
    }

    public void Undeploy(string chainId)
    {
        var def = Definition(chainId);
        Pool.Del(chainId);
        def.Info.Disabled = true;
        Rules.Save(chainId, def);
    }

    public void SetMain(string chainId)
    {
        if (Pool.Get(chainId) is null) throw new RuleGoException("请先部署规则链");
        Settings.Save(SettingStore.MainChainId, chainId);
    }

    public void Delete(string chainId)
    {
        Names.Require(chainId);
        Pool.Del(chainId);
        Rules.Delete(chainId);
        RunLogs.Delete(chainId, "");
        DebugData.Clear(chainId);
    }

    public void SaveBaseInfo(string chainId, RuleChainBaseInfo info)
    {
        Names.Require(chainId);
        var existing = Rules.Get(chainId);
        var def = existing is null ? new RuleChain { Info = info } : GoJson.Deserialize<RuleChain>(existing);
        if (def.Info.Id.Length == 0) def.Info.Id = chainId;
        (def.Info.AdditionalInfo, def.Info.Name, def.Info.Root, def.Info.DebugMode) = (info.AdditionalInfo, info.Name, info.Root, info.DebugMode);
        if (info.Configuration is not null) def.Info.Configuration = info.Configuration;
        FillInfo(def);
        Apply(chainId, def);
    }

    public void SaveConfiguration(string chainId, string key, object? value)
    {
        var def = Definition(chainId);
        (def.Info.Configuration ??= [])[key] = value;
        FillInfo(def);
        Apply(chainId, def);
    }

    private void Apply(string chainId, RuleChain def)
    {
        var dsl = GoJson.Serialize(def);
        if (Pool.Get(chainId) is { } e) e.ReloadSelf(dsl);
        else if (!def.Info.Disabled) Pool.New(chainId, dsl, Options.WithConfig(RuleConfig));
        Rules.Save(chainId, def);
        Settings.Save(SettingStore.LatestChainId, chainId);
    }

    public void InstallComponent(string id, string dsl, bool upgrade)
    {
        Names.Require(id);
        var node = new DynamicNode(id, dsl);
        GoJson.Deserialize<RuleChain>(dsl);
        var registry = RuleConfig.ComponentsRegistry!;
        if (upgrade) { try { registry.Unregister(id); } catch (RuleGoException) { } }
        registry.Register(node);
        Components.Save(id, dsl);
        Mcp?.AddComponent(id, node.Def());
    }

    public void UninstallComponent(string id)
    {
        Names.Require(id);
        Mcp?.Remove(id);
        try { RuleConfig.ComponentsRegistry!.Unregister(id); } catch (RuleGoException) { }
        Components.Delete(id);
    }

    public void Dispose() => Pool.Stop();
}

public sealed class WorkspaceManager : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Workspace>> _items = new();
    private readonly ServerConfig _config;
    private readonly ILogger _logger;
    public NodePool NodePool { get; }

    public WorkspaceManager(ServerConfig config, ILogger logger, NodePool pool) => (_config, _logger, NodePool) = (config, logger, pool);

    public void LoadAll()
    {
        var root = Path.Combine(_config.DataDir, "workflows");
        Directory.CreateDirectory(root);
        var names = Directory.EnumerateDirectories(root).Select(d => Path.GetFileName(d)!).Concat(_config.Users.Keys).Append(_config.DefaultUsername).Distinct().Where(Names.IsValid);
        foreach (var n in names)
        {
            try { _ = Create(n); }
            catch (Exception e) { _logger.Error($"Init {n} error: {e.Message}"); }
        }
    }

    private Workspace Create(string username) => _items.GetOrAdd(username, u => new(() => new Workspace(_config, _logger, NodePool, u))).Value;

    /// <summary>Only known users have a workspace; authentication alone never creates one for an arbitrary name.</summary>
    public Workspace? Get(string username)
    {
        if (_items.TryGetValue(username, out var w)) return w.Value;
        return _config.Users.ContainsKey(username) || username == _config.DefaultUsername ? Create(username) : null;
    }

    public void Dispose() { foreach (var w in _items.Values) if (w.IsValueCreated) w.Value.Dispose(); }
}
