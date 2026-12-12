using Microsoft.AspNetCore.Http;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
namespace RuleGo.AI.Endpoints;

public sealed class McpServerConfiguration
{
    [Field("Server Address", "Address to listen on, e.g. :8080", Required = true)] public string Server { get; set; } = "";
    [Field("Cert File", "TLS certificate file path")] public string CertFile { get; set; } = "";
    [Field("Cert Key File", "TLS private key file path")] public string CertKeyFile { get; set; } = "";
    [Field("Allow CORS", "Enable Cross-Origin Resource Sharing")] public bool AllowCors { get; set; }
    [Field("Server Name", "MCP server name. Defaults to RuleChain name")] public string Name { get; set; } = "";
    [Field("Server Version", "MCP server version. Defaults to RuleChain version")] public string Version { get; set; } = "";
    [Field("Base Path", "Root path for MCP endpoints. Defaults to /api/v1/rules/{ruleChain.id}/mcp")] public string BasePath { get; set; } = "";
}

/// <summary>
/// endpoint/mcpServer: serves rule chains as MCP tools over the SSE transport, on an HTTP server shared with the rest endpoint. Each
/// route is one tool named by its from path; its args are the description and an optional input schema. Without a schema the chain's
/// inputSchema is used, else one string parameter per ${msg.x} variable the chain reads, else one inMessage object.
/// </summary>
public sealed class McpServerEndpoint : EndpointBase, ISharedNode, IConnectionStatus, IDesc
{
    public const string TypeName = Keys.EndpointTypePrefix + "mcpServer";
    public const string KeyInMessage = "inMessage", KeyId = "id";
    private RestEndpoint _rest = new();
    private RuleChain? _ruleChain;
    private string _basePath = "", _baseFullPath = "", _sseServerId = "";
    private bool _defaultBasePath;
    private McpToolServer? _mcp;
    private McpSseServer? _sse;
    private readonly Lock _lock = new();

    public McpServerConfiguration Config { get; } = new() { Server = ":6334" };
    public McpSseServerPool Pool { get; set; } = McpSseServerPool.Default;
    public override string Type => TypeName;
    public override string Id => Config.Server;
    public override INode New() => new McpServerEndpoint();
    public string Desc => "Expose RuleChains as MCP tools via SSE transport. Supports dynamic tool registration, route targeting and CORS";
    public object? GetInstance() => this;
    public StatusInfo ConnectionStatus() => _rest.ConnectionStatus();
    public string BasePath => _basePath;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Logger = ruleConfig.Logger;
        _rest = new();
        var c = configuration.Copy();
        c["server"] = Config.Server;
        _rest.Init(ruleConfig, c);
        _ruleChain = GetRuleChainDefinition(configuration);
        if (_ruleChain is not null)
        {
            if (Config.Name.Length == 0) Config.Name = _ruleChain.Info.Name;
            if (Config.Version.Length == 0 && _ruleChain.Info.GetAdditionalInfo("version") is { } v) Config.Version = Str.ToString(v);
        }
        if (Config.Name.Length == 0) Config.Name = "RuleGo MCP Server";
        if (Config.Version.Length == 0) Config.Version = "1.0.0";
        var b = Config.BasePath.Trim();
        if (b.Length == 0)
        {
            if (_ruleChain is not null)
            {
                b = "/api/v1/rules/:id/mcp";
                _baseFullPath = "/api/v1/rules/" + _ruleChain.Info.Id + "/mcp";
                _defaultBasePath = true;
            }
        }
        else _baseFullPath = b;
        if (b.Length == 0) throw new RuleGoException("basePath can not be empty");
        _basePath = b.StartsWith('/') ? b : "/" + b;
    }

    public McpToolServer McpServer
    {
        get { lock (_lock) return _mcp ??= new McpToolServer(Config.Name, Config.Version, Logger); }
    }

    public McpSseServer SseServer
    {
        get { lock (_lock) return _sse ??= new McpSseServer(McpServer, _baseFullPath, Logger); }
    }

    public override string AddRouter(Router router, params object?[] args)
    {
        if (router is null) throw new RuleGoException("router can not nil");
        var desc = args.Length > 0 ? Str.ToString(args[0]) : "";
        var inputSchema = args.Length > 1 ? Str.ToString(args[1]) : "";
        try { AddTool(router, desc, inputSchema); }
        catch (Exception e) when (e is not RuleGoException) { throw new RuleGoException($"addRouter err :{e.Message}", e); }
        return router.Id;
    }

    public override void RemoveRouter(string routerId, params object?[] args)
    {
        routerId = routerId.Trim();
        RouterStorage.TryRemove(routerId, out _);
        DeleteTools(routerId);
    }

    public void DeleteTools(params string[] names) { lock (_lock) _mcp?.DeleteTools(names); }

    private void AddTool(Router router, string desc, string inputSchema)
    {
        if (router.Id.Length == 0) router.Id = router.FromPath;
        RouterStorage[router.Id] = router;
        var to = router.FromFlow?.ToFlow?.Path ?? "";
        if (to.Length == 0) throw new RuleGoException("to executor is empty");
        var values = to.Split(':');
        var chainId = values[0];
        var startNodeId = values.Length > 1 ? values[1] : "";
        var toolName = router.FromPath;
        if (desc.Length == 0) desc = toolName;
        var pool = router.RuleEnginePool;
        RuleChain def;
        if (_ruleChain is not null && _ruleChain.Info.Id == chainId) def = _ruleChain;
        else def = pool.Get(chainId)?.Definition ?? throw new RuleGoException($"chainId:{chainId} not found");
        AddToolsFromChain(chainId, startNodeId, def, toolName, desc, inputSchema, pool);
    }

    /// <summary>Registers the chain as a tool; the schema is the one given, else the chain's inputSchema, else built from its ${msg.x} variables.</summary>
    public void AddToolsFromChain(string chainId, string startNodeId, RuleChain def, string toolName, string toolDesc, string inputSchema, IRuleEnginePool pool)
    {
        if (toolDesc.Length == 0)
        {
            toolDesc = def.Info.Name;
            if (Str.ToString(def.Info.GetAdditionalInfo("description")) is { Length: > 0 } d) toolDesc = d;
        }
        if (toolDesc.Length == 0) return;
        JsonObject tool;
        if (inputSchema.Length > 0) tool = McpToolServer.NewToolWithRawSchema(toolName, toolDesc, ParseSchema(inputSchema));
        else if (def.Info.AdditionalInfo?.TryGetValue("inputSchema", out var s) == true)
            tool = McpToolServer.NewToolWithRawSchema(toolName, toolDesc, ParseSchema(s as string ?? GoJson.Serialize(s)));
        else
        {
            var vars = VarsOf(def, startNodeId, pool);
            if (vars.Count > 0)
            {
                var props = new JsonObject();
                foreach (var v in vars) props[v] = new JsonObject { ["description"] = "input param: " + v, ["type"] = "string" };
                tool = McpToolServer.NewTool(toolName, toolDesc, props, vars);
            }
            else
                tool = McpToolServer.NewTool(toolName, toolDesc, new JsonObject
                {
                    [KeyInMessage] = new JsonObject { ["description"] = "input message", ["properties"] = new JsonObject(), ["type"] = "object" },
                });
        }
        McpServer.AddTool(tool, (ctx, args) => CallChainAsync(ctx, chainId, startNodeId, pool, args));
    }

    private static JsonNode ParseSchema(string schema)
    {
        try { return JsonNode.Parse(schema) ?? throw new JsonException("null schema"); }
        catch (JsonException e) { throw new RuleGoException($"invalid inputSchema: {e.Message}", e); }
    }

    private static List<string> VarsOf(RuleChain def, string startNodeId, IRuleEnginePool pool)
    {
        List<string> vars;
        if (startNodeId.Length == 0) vars = DslUtil.ParseVars(Keys.Msg, def);
        else if (DslUtil.IsFlowNode(def, startNodeId) && pool.Get(startNodeId) is { } sub) vars = DslUtil.ParseVars(Keys.Msg, sub.Definition);
        else vars = DslUtil.ParseVars(Keys.Msg, def, startNodeId);
        vars.Sort(StringComparer.Ordinal);
        return vars;
    }

    /// <summary>Runs the chain with the arguments (inMessage as is, else all of them as JSON) and returns its first ending as the result.</summary>
    private async Task<JsonObject> CallChainAsync(Context ctx, string chainId, string startNodeId, IRuleEnginePool pool, Dict? args)
    {
        var engine = pool.Get(chainId) ?? throw new RuleGoException($"rule chain not found: {chainId}");
        var msg = args is null ? "" : args.TryGetValue(KeyInMessage, out var p) ? Str.ToString(p) : GoJson.Serialize(args);
        var done = new TaskCompletionSource<(string Data, Exception? Err)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opts = new List<RuleContextOption>();
        if (startNodeId.Length > 0) opts.Add(Options.StartNode(startNodeId));
        opts.Add(Options.WithContext(ctx));
        opts.Add(Options.OnEnd((_, m, err, _) => done.TrySetResult((err is null ? m.GetData() : "", err))));
        engine.OnMsg(RuleMsg.FromJson(msg), [.. opts]);
        var (data, error) = await done.Task.WaitAsync(ctx.Token).ConfigureAwait(false);
        if (error is null) return McpToolServer.TextResult(data);
        Logger?.Error($"Tool execution failed for chain {chainId}: {error.Message}");
        return McpToolServer.TextResult($"Execution error: {error.Message}", isError: true);
    }

    private async Task ServeFromPoolAsync(HttpContext http, IReadOnlyDictionary<string, string> args)
    {
        var server = args.TryGetValue(KeyId, out var id) ? Pool.Get(id) : null;
        await (server ?? SseServer).ServeAsync(http).ConfigureAwait(false);
    }

    private async Task ServeAsync(HttpContext http)
    {
        if (Config.AllowCors) http.Response.Headers.AccessControlAllowOrigin = "*";
        await SseServer.ServeAsync(http).ConfigureAwait(false);
    }

    public override async Task StartAsync()
    {
        OnEventHandler?.Invoke(EndpointEvents.InitServer, this);
        if (_defaultBasePath)
        {
            _rest.RegisterHandler("GET", _basePath + "/sse", ServeFromPoolAsync);
            _rest.RegisterHandler("POST", _basePath + "/message", ServeFromPoolAsync);
        }
        else
        {
            _rest.RegisterHandler("GET", _basePath + "/sse", (h, _) => ServeAsync(h));
            _rest.RegisterHandler("POST", _basePath + "/message", (h, _) => ServeAsync(h));
        }
        await _rest.StartAsync().ConfigureAwait(false);
        if (_defaultBasePath && _ruleChain is not null)
        {
            _sseServerId = _ruleChain.Info.Id.Length > 0 ? _ruleChain.Info.Id : Config.Name;
            Pool.Add(_sseServerId, SseServer);
        }
    }

    public override void Destroy()
    {
        lock (_lock) _sse?.Dispose();
        if (!_defaultBasePath)
        {
            try
            {
                _rest.UnregisterHandler("GET", _basePath + "/sse");
                _rest.UnregisterHandler("POST", _basePath + "/message");
            }
            catch (RuleGoException) { }
        }
        _rest.Destroy();
        if (_sseServerId.Length > 0) Pool.Delete(_sseServerId);
        base.Destroy();
    }
}
