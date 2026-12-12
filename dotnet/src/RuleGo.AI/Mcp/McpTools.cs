using RuleGo.AI.Tools;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Mcp;

/// <summary>MCP tools as agent tools (Go tool/mcp): from a host's provider, from a remote server, and the generic mcp_tool.</summary>
public static class McpTools
{
    public const string ToolName = "mcp_tool";
    internal static readonly TimeSpan RemoteCallTimeout = TimeSpan.FromSeconds(420);
    internal const string DefaultClientName = "RuleGo AI Agent", DefaultClientVersion = "1.0.0";

    /// <summary>Optional captioner for images MCP tools return: (ctx, mimeType, base64) → description.</summary>
    public static Func<Context, string, string, Task<string>>? ImageCaptionHook { get; set; }

    /// <summary>An empty filter or "*" matches every name.</summary>
    public static bool MatchTool(string name, IReadOnlyCollection<string>? filter) =>
        filter is not { Count: > 0 } || filter.Any(f => f == "*" || f == name);

    internal static JsonObject? ParseSchema(string? schema)
    {
        if (string.IsNullOrEmpty(schema)) return null;
        try { return JsonNode.Parse(schema) as JsonObject; }
        catch (JsonException) { return null; }
    }

    internal static Dict ParseArgs(string arguments)
    {
        if (arguments.Length == 0) return [];
        try { return GoJson.Parse(arguments) as Dict ?? []; }
        catch (Exception e) when (e is RuleGoException or JsonException) { throw new RuleGoException($"解析参数失败: {e.Message}", e); }
    }

    /// <summary>The provider's tools passing the filter.</summary>
    public static List<IInvokableTool> FromProvider(IMcpToolProvider provider, IReadOnlyCollection<string>? names)
    {
        IReadOnlyList<McpToolDefinition> defs;
        try { defs = provider.ListToolDefinitions(); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new RuleGoException($"列出 MCP 工具失败: {e.Message}", e); }
        return [.. defs.Where(d => MatchTool(d.Name, names)).Select(d => (IInvokableTool)new ProviderToolAdapter(provider, d))];
    }

    /// <summary>Connects to the server (retrying once) and returns its tools passing the filter; they share one lazily re-opened connection.</summary>
    public static async Task<List<IInvokableTool>> FromRemoteAsync(string server, IReadOnlyCollection<string>? names, CancellationToken ct = default)
    {
        var conn = new RemoteMcpConnection(server);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RemoteCallTimeout);
        for (var attempt = 0; ; attempt++)
        {
            var client = await conn.GetAsync(cts.Token).ConfigureAwait(false);
            try
            {
                var tools = await client.ListToolsAsync(cts.Token).ConfigureAwait(false);
                return [.. tools.Where(t => MatchTool(t.Name, names)).Select(t => (IInvokableTool)new RemoteToolAdapter(t, conn))];
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await conn.ResetAsync().ConfigureAwait(false);
                if (attempt >= 1 || cts.IsCancellationRequested) throw new RuleGoException($"获取远程 MCP 工具列表失败: {e.Message}", e);
            }
        }
    }

    /// <summary>"[图片: mime]", plus a sink marker when the run keeps tool images and a caption when the hook gives one.</summary>
    internal static async Task<string> DescribeImageAsync(Context ctx, string mime, string data)
    {
        var text = $"[图片: {mime}]";
        if (ImageSink.Of(ctx) is { } sink) text += "\n" + ImageSink.Marker(sink.Add($"data:{mime};base64,{data}"));
        if (ImageCaptionHook is not { } hook) return text;
        using var h = ctx.WithTimeout(TimeSpan.FromSeconds(60));
        try
        {
            var desc = (await hook(h.Context, mime, data).ConfigureAwait(false)).Trim();
            return desc.Length == 0 ? text : text + "\n图片内容描述: " + desc;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { return text; }
    }

    /// <summary>Formats a remote result as the Go tools do, describing images and adding structured content.</summary>
    internal static async Task<string> FormatAsync(Context ctx, McpCallResult r)
    {
        var images = new Dictionary<JsonObject, string>();
        foreach (var c in r.Content.Where(c => c["type"]?.GetValue<string>() == "image"))
            images[c] = await DescribeImageAsync(ctx, c["mimeType"]?.GetValue<string>() ?? "", c["data"]?.GetValue<string>() ?? "").ConfigureAwait(false);
        var queue = new Queue<string>(images.Values);
        return McpClient.FormatResult(r, (_, _) => queue.Dequeue(), structured: true);
    }

    /// <summary>Registers mcp_tool: a definition with a factory and an unconnected instance.</summary>
    public static void RegisterDefault() => ToolRegistry.Default.RegisterDef(new ToolDefinition
    {
        Name = ToolName, Desc = "调用 MCP (Model Context Protocol) 服务器提供的工具", Config = new McpToolConfig(),
        Factory = m =>
        {
            var cfg = new McpToolConfig();
            Maps.Decode(m, cfg);
            return new McpTool(cfg);
        },
        Instance = new McpTool(new McpToolConfig()),
    });

    /// <summary>The registry's tools as an MCP tool provider, for hosts that serve them (Go Registry.AsMCPToolProvider).</summary>
    public static IMcpToolProvider AsMcpToolProvider(this ToolRegistry registry) => new RegistryProvider(registry);

    private sealed class RegistryProvider(ToolRegistry r) : IMcpToolProvider
    {
        public IReadOnlyList<McpToolDefinition> ListToolDefinitions() =>
            [.. r.List().Select(i => new McpToolDefinition(i.Name, i.Desc, i.Parameters?.ToJsonString() ?? """{"type":"object","properties":{}}"""))];

        public Task<string> CallToolAsync(Context ctx, string toolName, Dict args)
        {
            var t = r.Get(toolName) ?? throw new RuleGoException($"工具 {toolName} 未注册");
            return t is IInvokableTool inv ? inv.InvokeAsync(ctx, GoJson.Serialize(args)) : throw new RuleGoException($"工具 {toolName} 不支持同步调用");
        }
    }
}

/// <summary>One tool of a host's provider (Go MCPToolAdapter).</summary>
public sealed class ProviderToolAdapter(IMcpToolProvider provider, McpToolDefinition def) : IInvokableTool
{
    public ToolInfo Info(Context ctx) => new(def.Name, def.Description, McpTools.ParseSchema(def.InputSchema));
    public Task<string> InvokeAsync(Context ctx, string arguments) => provider.CallToolAsync(ctx, def.Name, McpTools.ParseArgs(arguments));
}

/// <summary>A lazily connected client to one server, dropped after a failure so the next call reconnects.</summary>
public sealed class RemoteMcpConnection(string server, string clientName = McpTools.DefaultClientName, string clientVersion = McpTools.DefaultClientVersion) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private McpClient? _client;

    public async Task<McpClient> GetAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try { return _client ??= await McpClient.ConnectAsync(server, clientName, clientVersion, ct).ConfigureAwait(false); }
        finally { _lock.Release(); }
    }

    public async Task ResetAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }
        finally { _lock.Release(); }
    }

    public void Dispose()
    {
        ResetAsync().GetAwaiter().GetResult();
        _lock.Dispose();
    }
}

/// <summary>One tool of a remote server: calls get 420s unless the context has a deadline, and one reconnect-and-retry (Go RemoteMCPToolAdapter).</summary>
public sealed class RemoteToolAdapter(McpToolInfo tool, RemoteMcpConnection conn) : IInvokableTool
{
    public ToolInfo Info(Context ctx) => new(tool.Name, tool.Description, tool.InputSchema?.DeepClone() as JsonObject);

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var args = McpTools.ParseArgs(arguments);
        using var h = ctx.Deadline is null ? ctx.WithTimeout(McpTools.RemoteCallTimeout) : null;
        var c = h?.Context ?? ctx;
        McpCallResult result;
        for (var attempt = 0; ; attempt++)
        {
            var client = await conn.GetAsync(c.Token).ConfigureAwait(false);
            try
            {
                result = await client.CallToolAsync(tool.Name, args, c.Token).ConfigureAwait(false);
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone)
            {
                await conn.ResetAsync().ConfigureAwait(false);
                if (attempt >= 1 || c.IsDone) throw new RuleGoException($"调用远程 MCP 工具失败: {e.Message}", e);
            }
        }
        return await McpTools.FormatAsync(c, result).ConfigureAwait(false);
    }
}

public sealed class McpToolConfig
{
    [JsonName("server"), Field("MCP服务器", "MCP 服务器地址，可以是命令行或 HTTP URL")] public string Server { get; set; } = "";
    [JsonName("timeout"), Field("超时时间", "MCP 连接超时时间（秒）")] public int Timeout { get; set; } = 30;
    [JsonName("client_name"), Field("客户端名称", "MCP 客户端名称")] public string ClientName { get; set; } = McpTools.DefaultClientName;
    [JsonName("client_version"), Field("客户端版本", "MCP 客户端版本")] public string ClientVersion { get; set; } = McpTools.DefaultClientVersion;
}

/// <summary>mcp_tool: calls any tool of one MCP server by name (Go tool/mcp mcpTool).</summary>
public sealed class McpTool : IInvokableTool, IDisposable
{
    private readonly McpToolConfig _cfg;
    private readonly RemoteMcpConnection _conn;

    public McpTool(McpToolConfig cfg)
    {
        _cfg = cfg;
        if (_cfg.Timeout <= 0) _cfg.Timeout = 30;
        if (_cfg.ClientName.Length == 0) _cfg.ClientName = McpTools.DefaultClientName;
        if (_cfg.ClientVersion.Length == 0) _cfg.ClientVersion = McpTools.DefaultClientVersion;
        _conn = new RemoteMcpConnection(_cfg.Server, _cfg.ClientName, _cfg.ClientVersion);
    }

    public ToolInfo Info(Context ctx) => new(McpTools.ToolName, $"调用 MCP 服务器提供的工具。连接到: {_cfg.Server}", ToolSchema.Obj(["tool_name"],
        ("tool_name", ToolSchema.Prop("string", "MCP 工具名称")),
        ("arguments", ToolSchema.Prop("object", "MCP 工具参数（键值对）"))));

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        Dict p;
        try { p = GoJson.Parse(arguments) as Dict ?? throw new RuleGoException("not an object"); }
        catch (Exception e) when (e is RuleGoException or JsonException) { throw new RuleGoException($"解析参数失败: {e.Message}", e); }
        if (p.GetValueOrDefault("tool_name") is not string { Length: > 0 } name) throw new RuleGoException("tool_name 不能为空");
        var args = p.GetValueOrDefault("arguments") as Dict ?? [];
        var client = await _conn.GetAsync(ctx.Token).ConfigureAwait(false);
        McpCallResult result;
        try { result = await client.CallToolAsync(name, args, ctx.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { throw new RuleGoException($"调用 MCP 工具失败: {e.Message}", e); }
        return await McpTools.FormatAsync(ctx, result).ConfigureAwait(false);
    }

    public void Dispose() => _conn.Dispose();
}
