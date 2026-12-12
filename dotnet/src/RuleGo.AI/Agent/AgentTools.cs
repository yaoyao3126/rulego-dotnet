using RuleGo.AI.Aspects;
using RuleGo.AI.Mcp;
using RuleGo.AI.Settings;
using RuleGo.AI.Tools;
namespace RuleGo.AI.Agent;

/// <summary>A tool that runs a rule chain: the arguments go in as a TOOL_CALL JSON message, the chain's last output comes back (Go RuleGoTool).</summary>
public sealed class RuleGoTool(ToolConfig config) : IInvokableTool
{
    public ToolConfig Config { get; } = config;

    public ToolInfo Info(Context ctx)
    {
        if (Config.Parameters.Length == 0) return new(Config.Name, Config.Description, new JsonObject { ["type"] = "object" });
        try { return new(Config.Name, Config.Description, JsonNode.Parse(Config.Parameters) as JsonObject ?? throw new JsonException("not an object")); }
        catch (JsonException e) { throw new RuleGoException($"invalid tool parameters for {Config.Name}: {e.Message}", e); }
    }

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var rc = AgentRunContext.RuleContext(ctx) ?? throw new RuleGoException("context 中未找到 RuleContext");
        if (Config.Type is not (ToolTypes.RuleChain or ToolTypes.Agent)) throw new RuleGoException($"不支持的工具类型: {Config.Type}");
        var msg = rc.NewMsg(AiKeys.MsgTypeToolCall, new Metadata(), arguments);
        msg.DataType = DataTypes.Json;
        var timeout = Config.Timeout > 0 ? TimeSpan.FromMilliseconds(Config.Timeout) : TimeSpan.FromSeconds(AiDefaults.ToolTimeoutSec);
        var gate = new Lock();
        string result = "";
        Exception? error = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = rc.TellFlow(Config.TargetId, msg, Options.WithContext(ctx),
            Options.OnEnd((_, m, err, _) => { lock (gate) { if (err is not null) error = err; else result = m.GetData(); } }),
            Options.OnAllNodeCompleted(() => done.TrySetResult()));
        _ = flow.ContinueWith(t => { if (t.Exception is { } e) { lock (gate) error ??= e.InnerException ?? e; done.TrySetResult(); } }, TaskScheduler.Default);
        var timer = Task.Delay(timeout, ctx.Token);
        var first = await Task.WhenAny(done.Task, timer).ConfigureAwait(false);
        lock (gate)
        {
            if (first != done.Task)
                error = ctx.IsDone ? ctx.Err ?? new OperationCanceledException() : new RuleGoException($"rulego tool execution timeout after {Str.GoDuration(timeout)}");
            if (error is not null) throw error as RuleGoException ?? new RuleGoException(error.Message, error);
            return result;
        }
    }
}

/// <summary>Options for building an agent's tools.</summary>
public sealed record ToolOptions(Config RuleConfig, IRuleEnginePool? EnginePool, bool WrapVisual, ToolWrapOptions WrapOptions, ILogger? Logger = null);

/// <summary>Builds an agent's tools from its configuration (Go agent factory CreateTools).</summary>
public static class AgentTools
{
    public const string DefaultAgentInputSchema = """
{
	"type": "object",
	"properties": {
		"messages": {
			"type": "array",
			"description": "OpenAI format messages array. When user provides images, you MUST include image_url content parts with the image URL or base64 data.",
			"items": {
				"type": "object",
				"properties": {
					"role": {
						"type": "string",
						"enum": ["user", "assistant", "system"]
					},
					"content": {
						"oneOf": [
							{
								"type": "string",
								"description": "Simple text message"
							},
							{
								"type": "array",
								"description": "Multimodal content array with text and images",
								"items": {
									"oneOf": [
										{
											"type": "object",
											"properties": {
												"type": {
													"type": "string",
													"const": "text"
												},
												"text": {
													"type": "string",
													"description": "Text content"
												}
											},
											"required": ["type", "text"]
										},
										{
											"type": "object",
											"properties": {
												"type": {
													"type": "string",
													"const": "image_url"
												},
												"image_url": {
													"type": "object",
													"properties": {
														"url": {
															"type": "string",
															"description": "Image URL or base64 data URI (data:image/...;base64,...)"
														}
													},
													"required": ["url"]
												}
											},
											"required": ["type", "image_url"]
										}
									]
								}
							}
						]
					}
				},
				"required": ["role", "content"]
			}
		},
		"message": {
			"type": "string",
			"description": "Simple text message (alternative to messages array)"
		}
	}
}
""";

    /// <summary>The tools, and the first one that lists skills dynamically.</summary>
    public static (List<AgentTool> Tools, IDynamicSkillLister? SkillLister) Create(IEnumerable<ToolConfig> configs, ToolOptions opts)
    {
        var tools = new List<AgentTool>();
        IDynamicSkillLister? lister = null;
        foreach (var tc in configs)
        {
            if (tc.Type == ToolTypes.Mcp) tools.AddRange(CreateMcp(tc, opts));
            else
            {
                var (tool, sl) = CreateOne(tc, opts);
                lister ??= sl;
                tools.Add(tool);
            }
        }
        return (tools, lister);
    }

    private static List<AgentTool> CreateMcp(ToolConfig tc, ToolOptions opts)
    {
        var server = tc.Config?.GetValueOrDefault("server") as string ?? "";
        var names = (tc.Config?.GetValueOrDefault("tools") as IEnumerable<object?>)?.OfType<string>().ToList();
        List<IInvokableTool> tools = server switch
        {
            "self" => McpTools.FromProvider(opts.RuleConfig.GetUdf(Keys.McpToolProvider) as IMcpToolProvider
                ?? throw new RuleGoException("mcp_tool_provider 未在 RuleConfig UDF 中注册，self 模式无法使用"), names),
            "" => throw new RuleGoException("mcp 工具配置缺少 server 字段"),
            _ => Task.Run(() => McpTools.FromRemoteAsync(server, names)).GetAwaiter().GetResult(),
        };
        return [.. tools.Select(t =>
        {
            var info = t.Info(Context.Background);
            return new AgentTool(info, opts.WrapVisual ? new VisualToolWrapper(t, opts.WrapOptions with { Name = info.Name, ToolType = ToolTypeNames.Mcp, TargetId = info.Name }) : t);
        })];
    }

    private static (AgentTool Tool, IDynamicSkillLister? Lister) CreateOne(ToolConfig tc, ToolOptions opts)
    {
        IAiTool instance;
        switch (tc.Type)
        {
            case ToolTypes.Agent:
                tc = FillAgentToolInfo(tc, opts.EnginePool, opts.Logger);
                instance = new RuleGoTool(tc);
                break;
            case ToolTypes.RuleChain:
                instance = new RuleGoTool(tc);
                break;
            case ToolTypes.Builtin or "":
                instance = FromFactory(tc) ?? ToolRegistry.FromConfig(opts.RuleConfig, tc.Name) ?? ToolRegistry.Default.Get(tc.Name)
                    ?? throw new RuleGoException($"tool not found: {tc.Name}");
                break;
            default:
                throw new RuleGoException($"unsupported tool type: {tc.Type}");
        }
        var info = instance.Info(Context.Background);
        var lister = instance as IDynamicSkillLister;
        if (instance is not IInvokableTool inv) throw new RuleGoException($"tool {tc.Name} is not invokable");
        if (opts.WrapVisual)
        {
            var (type, target) = tc.Type switch
            {
                ToolTypes.Builtin => (ToolTypeNames.Builtin, tc.Name),
                ToolTypes.RuleChain => (ToolTypeNames.RuleChain, tc.TargetId),
                ToolTypes.Agent => (ToolTypeNames.SubAgent, tc.TargetId),
                _ => (ToolTypeNames.Unknown, tc.Name),
            };
            inv = new VisualToolWrapper(inv, opts.WrapOptions with { Name = tc.Name, ToolType = type, TargetId = target });
        }
        return (new AgentTool(info, inv), lister);
    }

    private static IAiTool? FromFactory(ToolConfig tc)
    {
        if (ToolRegistry.Default.GetDef(tc.Name) is not { Factory: { } factory }) return null;
        try { return factory(tc.Config ?? []); }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    /// <summary>Fills an agent tool's name, description and parameters from the target chain (its inputSchema, else the default schema).</summary>
    internal static ToolConfig FillAgentToolInfo(ToolConfig tc, IRuleEnginePool? pool, ILogger? logger)
    {
        if (tc.Name.Length > 0 && tc.Description.Length > 0 && tc.Parameters.Length > 0) return tc;
        if (tc.TargetId.Length == 0 || pool is null) return tc;
        tc = new ToolConfig { Type = tc.Type, Name = tc.Name, Description = tc.Description, TargetId = tc.TargetId, Parameters = tc.Parameters, Config = tc.Config, Timeout = tc.Timeout };
        if (pool.Get(tc.TargetId) is not { } engine)
        {
            if (tc.Parameters.Length == 0) tc.Parameters = DefaultAgentInputSchema;
            logger?.Debug($"fillAgentToolInfo: target agent not yet registered: {tc.TargetId} (will be filled on reload)");
            return tc;
        }
        var def = engine.Definition;
        if (tc.Name.Length == 0) tc.Name = def.Info.Name;
        if (tc.Description.Length == 0 && def.Info.GetAdditionalInfo("description") is { } d) tc.Description = Str.ToString(d);
        if (tc.Parameters.Length == 0) tc.Parameters = AgentInputSchema(def);
        return tc;
    }

    internal static string AgentInputSchema(RuleChain def) => def.Info.GetAdditionalInfo("inputSchema") switch
    {
        string { Length: > 0 } s => s,
        Dict m when GoJson.Serialize(m) is { Length: > 2 } json => json,
        _ => DefaultAgentInputSchema,
    };
}
