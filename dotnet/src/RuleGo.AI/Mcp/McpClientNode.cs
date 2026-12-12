using RuleGo.Components;
namespace RuleGo.AI.Mcp;

public sealed class McpClientConfiguration
{
    [Field("MCP Server", "MCP server address, supports HTTP URL or stdio command", Required = true)] public string Server { get; set; } = "";
    [Field("Tool Name", "Remote MCP tool name to call. Supports ${metadata.xxx} and ${msg.xxx} expressions")] public string ToolName { get; set; } = "";
    [Field("Arguments", "Tool arguments JSON template. Supports ${msg.xxx} and ${metadata.xxx} expressions. Falls back to message body")] public string Args { get; set; } = "";
    [Field("Tool Filter", "Filter tools for ToolProvider registration. Empty means all. Supports * wildcard")] public List<string>? ToolFilter { get; set; }
}

/// <summary>
/// ai/mcpClient: calls a tool of a remote MCP server and puts its text in the message body. Once started it is also the chain's
/// mcp_tool_provider, so agents with an mcp "self" tool use the server's tools (those passing the filter).
/// </summary>
public sealed class McpClientNode : NodeBase, IDesc, IMcpToolProvider, IDisposable
{
    public const string NodeType = "ai/mcpClient", DefaultClientName = "RuleGo MCP Client", DefaultClientVersion = "1.0.0";
    private readonly SemaphoreSlim _lock = new(1, 1);
    private McpClient? _client;
    private List<McpToolDefinition> _defs = [];
    private bool _started;
    private Template? _toolName, _args;
    private Config _ruleConfig = new();

    public McpClientConfiguration Config { get; } = new();
    public override string Type => NodeType;
    public override INode New() => new McpClientNode();
    public string Desc => "Connect to a remote MCP server, call MCP tools, and write results to the message body. Routes to Success/Failure";
    public bool Started => _started;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        _ruleConfig = ruleConfig;
        if (Config.Server.Length == 0) throw new RuleGoException("mcpClient server config is empty");
        if (Config.ToolName.Length > 0)
        {
            try { _toolName = Template.Create(Config.ToolName); }
            catch (RuleGoException e) { throw new RuleGoException($"mcpClient: invalid toolName template: {e.Message}", e); }
        }
        if (Config.Args.Length > 0)
        {
            try { _args = Template.Create(Config.Args); }
            catch (RuleGoException e) { throw new RuleGoException($"mcpClient: invalid args template: {e.Message}", e); }
        }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var toolName = ResolveToolName(ctx, msg);
        if (toolName.Length == 0)
        {
            await ctx.TellFailure(msg, new RuleGoException("mcpClient: toolName is empty, set config.toolName or metadata.mcpToolName")).ConfigureAwait(false);
            return;
        }
        string result;
        try
        {
            if (!_started) await StartAsync(ctx.Context.Token).ConfigureAwait(false);
            result = await CallToolAsync(ctx.Context, toolName, ResolveArgs(ctx, msg)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.Context.IsDone)
        {
            await ctx.TellFailure(msg, e).ConfigureAwait(false);
            return;
        }
        msg.SetData(result);
        await ctx.TellSuccess(msg).ConfigureAwait(false);
    }

    private string ResolveToolName(IRuleContext ctx, RuleMsg msg) => _toolName is { } t
        ? t.ExecuteAsString(t.HasVar ? ctx.GetEnv(msg, true) : null)
        : msg.Metadata.GetValue("mcpToolName");

    /// <summary>The rendered args template, else the body; JSON objects as they are, anything else as {"message": text}.</summary>
    private Dict ResolveArgs(IRuleContext ctx, RuleMsg msg)
    {
        var text = _args is { } t ? t.ExecuteAsString(t.HasVar ? ctx.GetEnv(msg, true) : null) : msg.GetData();
        if (_args is null && text.Length == 0) return [];
        return GoJson.TryParse(text, out var v) && v is Dict d ? d : new Dict { ["message"] = text };
    }

    /// <summary>Connects, lists the server's tools and registers this node as the chain's MCP tool provider; a no-op once started.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started) return;
            McpClient client;
            try { client = await McpClient.ConnectAsync(Config.Server, DefaultClientName, DefaultClientVersion, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { throw new RuleGoException($"MCP client connect failed: {e.Message}", e); }
            List<McpToolInfo> tools;
            try { tools = await client.ListToolsAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw new RuleGoException($"MCP tool discovery failed: {e.Message}", e);
            }
            _client = client;
            _defs = [.. tools.Where(t => McpTools.MatchTool(t.Name, Config.ToolFilter))
                .Select(t => new McpToolDefinition(t.Name, t.Description, t.InputSchema?.ToJsonString() ?? """{"type":"object"}"""))];
            _started = true;
            _ruleConfig.RegisterUdf(Keys.McpToolProvider, this);
        }
        finally { _lock.Release(); }
    }

    public IReadOnlyList<McpToolDefinition> ListToolDefinitions() => [.. _defs];

    public Task<string> CallToolAsync(Context ctx, string toolName, Dict args)
    {
        if (!_defs.Exists(d => d.Name == toolName)) throw new RuleGoException($"MCP tool not found: {toolName}");
        return CallAsync(ctx, toolName, args);
    }

    private async Task<string> CallAsync(Context ctx, string toolName, Dict args)
    {
        var client = _client ?? throw new RuleGoException("MCP client not connected");
        McpCallResult result;
        try { result = await client.CallToolAsync(toolName, args, ctx.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { throw new RuleGoException($"调用远程 MCP 工具失败: {e.Message}", e); }
        return McpClient.FormatResult(result);
    }

    public override void Destroy()
    {
        _lock.Wait();
        try
        {
            if (_client is not null) Task.Run(() => _client.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            _client = null;
            _started = false;
        }
        finally { _lock.Release(); }
    }

    public void Dispose()
    {
        Destroy();
        _lock.Dispose();
    }
}
