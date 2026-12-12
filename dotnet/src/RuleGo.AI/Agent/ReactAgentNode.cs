using System.Runtime.CompilerServices;
using RuleGo.AI.Aspects;
using RuleGo.AI.Llm;
using RuleGo.AI.Settings;
using RuleGo.AI.Tools;
using RuleGo.AI.Tools.Common;
using RuleGo.AI.Utils;
using RuleGo.Components;
namespace RuleGo.AI.Agent;

public sealed class ReactAgentConfiguration : LlmConfig
{
    [Field("Max Steps", "Maximum number of reasoning-tool loops the agent can perform")] public int MaxStep { get; set; }
    [Field("Max Tool Output Length", "Truncate tool output beyond this length to prevent context overflow. Default 50000")] public int MaxToolOutputLength { get; set; }
    [Field("Stream Tool-call Check", "How to detect tool calls in streaming output (agents with tools only): empty=auto (no tools=firstContent, with tools=window), firstContent=decide on first text chunk, drain=consume whole stream first, window=keep watching 500ms after the first text chunk. Misrouted tool calls auto-switch the mode to drain and retry the turn")]
    public string StreamToolCallCheck { get; set; } = "";
    /// <summary>Whether the model takes images; unset means decided by the model name.</summary>
    [OmitEmpty] public bool? VisionModel { get; set; }
}

/// <summary>
/// ai/agent: a ReAct agent that reasons and calls tools (builtin, rule chains, sub-agents, MCP) until it can answer. With metadata
/// stream=true the answer streams down the Stream relation (tool progress included) and the full answer goes to Success.
/// </summary>
public sealed class ReactAgentNode : NodeBase, IDesc
{
    private const string SkillPromptMarker = "\n<!-- SKILL_LIST -->\n";
    private ReactAgent _agent = null!;
    private AgentAspectExecutor _executor = null!;
    private Template? _systemPrompt;
    private List<(string Role, Template Content)> _presets = [];
    private ILogger? _logger;
    private string _id = "", _name = "";
    private bool _vision;
    private IRuleEnginePool? _pool;

    public ReactAgentConfiguration Config { get; } = new()
    {
        Params = new() { Temperature = AiDefaults.Temperature, TopP = AiDefaults.TopP, FrequencyPenalty = AiDefaults.FrequencyPenalty, PresencePenalty = AiDefaults.PresencePenalty },
        MaxStep = 150,
    };
    public override string Type => "ai/agent";
    public override INode New() => new ReactAgentNode();
    public string Desc => "ReAct AI agent that iteratively reasons and calls tools to answer queries. Routes to Success/Failure";
    public IReadOnlyList<ToolInfo> Tools { get; private set; } = [];
    public MetricsCollector Metrics { get; } = new();

    internal static string MaskApiKey(string key) => key.Length <= 8 ? "****" : key[..4] + "****" + key[^4..];

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        ToolsShorthand.Normalize(configuration);
        Maps.Decode(configuration, Config);
        _logger = ruleConfig.Logger;
        _logger?.Debug($"ReactAgentNode.Init: Model={Config.Model}, URL={Config.Url}, Key={MaskApiKey(Config.Key)}");
        var p = Config.Params;
        if (p.Temperature == 0) p.Temperature = AiDefaults.Temperature;
        if (p.TopP == 0) p.TopP = AiDefaults.TopP;
        if (p.FrequencyPenalty == 0) p.FrequencyPenalty = AiDefaults.FrequencyPenalty;
        if (p.PresencePenalty == 0) p.PresencePenalty = AiDefaults.PresencePenalty;
        InitTemplates();
        var self = NodeUtils.GetSelfDefinition(configuration);
        (_id, _name) = (self.Id, self.Name);
        _pool = NodeUtils.GetChainCtx(configuration)?.GetRuleEnginePool();

        _vision = Config.VisionModel ?? ModelCapabilities.SupportsVision(Config.Model);
        AgentChatModel model;
        try { model = AgentChatModel.Create(Config, Config.MaxRetries, _vision, _logger); }
        catch (RuleGoException e) { throw new RuleGoException($"failed to create chat model: {e.Message}", e); }
        _executor = new AgentAspectExecutor(_logger);
        List<AgentTool> tools;
        IDynamicSkillLister? lister;
        try
        {
            (tools, lister) = AgentTools.Create(Config.Tools ?? [], new ToolOptions(ruleConfig, _pool, true, new ToolWrapOptions
            {
                AgentId = _name, AgentName = _name, AspectManager = _executor.Manager, MaxStep = Config.MaxStep,
                MaxToolOutputLength = Config.MaxToolOutputLength, Logger = _logger, Metrics = Metrics,
            }, _logger));
        }
        catch (Exception e) when (e is RuleGoException or JsonException) { throw new RuleGoException($"failed to create tools: {e.Message}", e); }
        var check = new StreamCheckState(StreamCheckModes.Resolve(Config.StreamToolCallCheck, tools.Count > 0));
        if (tools.Count > 0) _executor.StreamCheck = check;
        _agent = new ReactAgent(model, tools, Config.MaxStep, check, lister is null ? null : SkillModifier(lister), _logger);
        Tools = [.. tools.Select(t => t.Info)];
    }

    private void InitTemplates()
    {
        try
        {
            _systemPrompt = Config.SystemPrompt.Length > 0 ? Template.Create(Config.SystemPrompt) : null;
        }
        catch (RuleGoException e) { throw new RuleGoException($"failed to create system prompt template: {e.Message}", e); }
        try { _presets = [.. (Config.Messages ?? []).Select(m => (m.Role, Template.Create(m.ContentAsString())))]; }
        catch (RuleGoException e) { throw new RuleGoException($"failed to create message template: {e.Message}", e); }
    }

    /// <summary>Appends the skill instruction and list to the first system message (or adds one), replacing an earlier list (Go BuildSkillModifier).</summary>
    public static Func<Context, List<LlmMessage>, Task<List<LlmMessage>>> SkillModifier(IDynamicSkillLister lister) => async (ctx, input) =>
    {
        string list;
        try { list = await lister.ListSkillsAsync(ctx).ConfigureAwait(false); }
        catch (RuleGoException) { return input; }
        if (list.Length == 0) return input;
        var prompt = SkillPromptMarker + lister.SkillInstruction + "\n" + list;
        var i = input.FindIndex(m => m.Role == Roles.System);
        if (i < 0) return [LlmMessage.System(prompt), .. input];
        var result = new List<LlmMessage>(input);
        result[i] = LlmMessage.System(OriginalSystemContent(input[i].Content) + prompt);
        return result;
    };

    public static string OriginalSystemContent(string content) =>
        content.IndexOf(SkillPromptMarker, StringComparison.Ordinal) is var i and >= 0 ? content[..i] : content;

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var messages = AgentInputs.FromRuleMsg(ctx, msg, _systemPrompt, Config.SystemPrompt, _presets, Config.Model, _id, _logger);
        var runCtx = BuildRunContext(ctx);
        var chainId = ctx.RuleChain?.GetNodeId().Id is { Length: > 0 } cid ? cid : _name;
        runCtx = Emitters.OfOrRegistered(runCtx, ctx.RuleChain?.GetNodeId().Id ?? "") is { } em ? Emitters.With(runCtx, em) : runCtx;
        var input = BuildAgentInput(messages, msg);
        var opts = new ExecuteOptions(chainId, _name, msg, msg.Metadata.GetValue("sessionKey"));
        if (msg.Metadata.GetValue(AiKeys.Stream) == AiKeys.ValueTrue) await ExecuteStreamAsync(ctx, msg, runCtx, opts, input, messages).ConfigureAwait(false);
        else await ExecuteSyncAsync(ctx, msg, runCtx, opts, input, messages).ConfigureAwait(false);
    }

    private Context BuildRunContext(IRuleContext ctx)
    {
        var c = AgentRunContext.WithRuleContext(ctx.Context, ctx);
        c = AgentRunContext.WithRuleConfig(c, ctx.Config);
        if (_vision) c = ImageSink.With(c, new ImageSink());
        if (ToolDefaults.AllowDirs is { Count: > 0 } dirs) c = c.WithAllowDirs(dirs);
        if (ToolDefaults.AllowCrossDir) c = c.WithAllowCrossDir(true);
        c = AgentRunContext.WithStepCounter(c, new StrongBox<int>(0));
        c = DoomLoopDetector.With(c, new DoomLoopDetector());
        return AspectManager.With(c, _executor.Manager);
    }

    private static AgentInput BuildAgentInput(List<LlmMessage> messages, RuleMsg msg)
    {
        var input = new AgentInput
        {
            Messages = messages,
            OriginalMessages = [.. messages.Where(m => m.Role != Roles.System)],
            SystemPrompt = messages.FirstOrDefault(m => m.Role == Roles.System)?.Content ?? "",
            SessionKey = msg.Metadata.GetValue("sessionKey"),
            Metadata = msg.Metadata.Values(),
        };
        foreach (var m in messages)
            foreach (var (k, v) in m.Extra ?? [])
                if (v is string s) input.Metadata[k] = s;
        return input;
    }

    private string ResponseModel(Dictionary<string, string> metadata) =>
        metadata.GetValueOrDefault(AgentMeta.SessionModel)?.Trim() is { Length: > 0 } m ? m : Config.Model;

    public static void PutTokenMetadata(RuleMsg msg, TokenUsage usage, string model)
    {
        msg.Metadata.PutValue(AiKeys.Model, model);
        if (usage.TotalTokens <= 0) return;
        msg.Metadata.PutValue(AiKeys.PromptTokens, usage.PromptTokens.ToString(CultureInfo.InvariantCulture));
        msg.Metadata.PutValue(AiKeys.CompletionTokens, usage.CompletionTokens.ToString(CultureInfo.InvariantCulture));
        msg.Metadata.PutValue(AiKeys.TotalTokens, usage.TotalTokens.ToString(CultureInfo.InvariantCulture));
        msg.Metadata.PutValue(AiKeys.CachedTokens, usage.CachedTokens.ToString(CultureInfo.InvariantCulture));
    }

    public static void PutStreamEndMetadata(RuleMsg msg)
    {
        msg.Metadata.PutValue(AiKeys.StreamCompleted, AiKeys.ValueTrue);
        msg.Metadata.PutValue(AiKeys.Chunk, "");
    }

    public static void PutStreamChunkMetadata(RuleMsg msg, string model)
    {
        msg.Metadata.PutValue(AiKeys.Chunk, AiKeys.ValueTrue);
        msg.Metadata.Delete(AiKeys.StreamStart);
        if (model.Length > 0) msg.Metadata.PutValue(AiKeys.Model, model);
    }

    private static void TransferOutputMetadata(RuleMsg msg, AgentOutput output)
    {
        foreach (var (k, v) in output.Metadata) msg.Metadata.PutValue(k, v as string ?? Str.ToString(v));
    }

    private static RuleMsg TextCopy(RuleMsg msg, string data)
    {
        var m = msg.Copy();
        m.DataType = DataTypes.Text;
        m.SetData(data);
        return m;
    }

    private async Task ExecuteSyncAsync(IRuleContext ctx, RuleMsg msg, Context runCtx, ExecuteOptions opts, AgentInput input, List<LlmMessage> messages)
    {
        AgentOutput output;
        try
        {
            output = await _executor.ExecuteSyncAsync(runCtx, opts, input, messages,
                (c, msgs) => _agent.GenerateAsync(SessionModelContext.FromMetadata(c, input.Metadata), msgs)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await ctx.TellFailure(msg, new RuleGoException($"react agent generate failed: {e.Message}", e)).ConfigureAwait(false);
            return;
        }
        msg.DataType = DataTypes.Text;
        msg.SetData(output.Content);
        PutTokenMetadata(msg, output.TokenUsage, ResponseModel(input.Metadata));
        if (output.SkippedAI) TransferOutputMetadata(msg, output);
        await ctx.TellSuccess(msg).ConfigureAwait(false);
    }

    private async Task ExecuteStreamAsync(IRuleContext ctx, RuleMsg msg, Context runCtx, ExecuteOptions opts, AgentInput input, List<LlmMessage> messages)
    {
        using var sse = new SseHandler(ctx, msg);
        using var cancel = runCtx.WithCancel();
        var full = string.Equals(Config.StreamRetryMode, StreamRetryModes.Full, StringComparison.OrdinalIgnoreCase);
        var pipe = new StreamTellPipe(ctx, StreamTellPipe.DefaultCapacity, cancel.Cancel, full ? StreamTellPipe.DefaultBlockTimeout : TimeSpan.Zero, _logger);
        sse.UseQueue(pipe);
        var streamCtx = sse.Callback is { } cb ? AgentRunContext.WithSse(cancel.Context, cb) : cancel.Context;
        AgentOutput? output;
        Exception? err;
        try
        {
            (output, err) = await _executor.ExecuteStreamAsync(streamCtx, opts, input, messages,
                (c, msgs, onChunk) => _agent.StreamAsync(SessionModelContext.FromMetadata(c, input.Metadata), msgs, onChunk),
                async (content, reasoning, _) =>
                {
                    var chunk = TextCopy(msg, content);
                    if (reasoning.Length > 0) chunk.Metadata.PutValue(AiKeys.ReasoningContent, reasoning);
                    PutStreamChunkMetadata(chunk, ResponseModel(input.Metadata));
                    await pipe.EnqueueAsync(chunk).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        catch (Exception e) { (output, err) = (null, e); }
        await pipe.WaitAsync().ConfigureAwait(false);
        var model = ResponseModel(input.Metadata);
        if (pipe.Aborted || err is not null || output is null)
        {
            var end = TextCopy(msg, pipe.Aborted ? "流式响应中断：前端消费过慢或已断开连接" : err?.Message ?? "");
            PutStreamEndMetadata(end);
            await ctx.TellNext(end, RelationTypes.Stream, RelationTypes.Failure).ConfigureAwait(false);
            return;
        }
        if (output.SkippedAI)
        {
            var end = TextCopy(msg, output.Content);
            PutStreamEndMetadata(end);
            PutTokenMetadata(end, output.TokenUsage, model);
            TransferOutputMetadata(end, output);
            await ctx.TellSuccess(end).ConfigureAwait(false);
            return;
        }
        var streamEnd = TextCopy(msg, "");
        PutStreamEndMetadata(streamEnd);
        PutTokenMetadata(streamEnd, output.TokenUsage, model);
        await ctx.TellNext(streamEnd, RelationTypes.Stream).ConfigureAwait(false);
        var final = TextCopy(msg, output.Content);
        PutStreamEndMetadata(final);
        final.Metadata.PutValue(AiKeys.FullContent, AiKeys.ValueTrue);
        PutTokenMetadata(final, output.TokenUsage, model);
        await ctx.TellNext(final, RelationTypes.Success).ConfigureAwait(false);
    }
}
