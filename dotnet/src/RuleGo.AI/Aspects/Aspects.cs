using RuleGo.AI.Llm;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Aspects;

/// <summary>Where in an agent run an aspect applies.</summary>
public sealed class AgentPoint
{
    public string AgentId { get; set; } = "";
    public string AgentName { get; set; } = "";
    /// <summary>agent, react_agent, ...</summary>
    public string AgentType { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string MessageType { get; set; } = "";
    /// <summary>Set during tool calls.</summary>
    public string ToolName { get; set; } = "";
    public ConcurrentDictionary<string, string> Metadata { get; init; } = new();
}

public sealed class AgentInput
{
    public List<LlmMessage> Messages { get; set; } = [];
    public string SystemPrompt { get; set; } = "";
    public Dict Context { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
    public string SessionKey { get; set; } = "";
    /// <summary>Filled by the session aspect.</summary>
    public List<LlmMessage> HistoryMessages { get; set; } = [];
    /// <summary>The input messages before history was merged, without the system message.</summary>
    public List<LlmMessage> OriginalMessages { get; set; } = [];
}

public sealed class AgentOutput
{
    public string Content { get; set; } = "";
    public List<LlmMessage> Messages { get; set; } = [];
    public List<LlmMessage> OriginalMessages { get; set; } = [];
    public List<ToolCallResult> ToolCalls { get; set; } = [];
    public TokenUsage TokenUsage { get; set; } = new();
    /// <summary>Milliseconds.</summary>
    public long Duration { get; set; }
    public Dict Metadata { get; set; } = [];
    public string SessionKey { get; set; } = "";
    public bool IsSuccess { get; set; }
    public Exception? Error { get; set; }
    /// <summary>An around aspect answered without calling the model.</summary>
    public bool SkippedAI { get; set; }
}

public sealed record TokenUsage(int PromptTokens = 0, int CompletionTokens = 0, int TotalTokens = 0, int CachedTokens = 0)
{
    public static TokenUsage From(LlmUsage? u) => u is null ? new() : new(u.PromptTokens, u.CompletionTokens, u.TotalTokens, u.CachedTokens);
}

public static class ToolTypeNames
{
    public const string Builtin = "builtin", RuleChain = "rulechain", SubAgent = "subagent", Mcp = "mcp", Unknown = "unknown";
}

public sealed class ToolCallInfo
{
    public string CallId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>JSON text.</summary>
    public string Arguments { get; set; } = "";
    /// <summary>One of <see cref="ToolTypeNames"/>.</summary>
    public string ToolType { get; set; } = "";
    /// <summary>Rule chain id or tool id.</summary>
    public string TargetId { get; set; } = "";
    public DateTimeOffset StartTime { get; set; }
}

public sealed class ToolCallResult
{
    public string CallId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Result { get; set; } = "";
    public Exception? Error { get; set; }
    public long Duration { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class StreamChunk
{
    public string Content { get; set; } = "";
    public bool IsToolCall { get; set; }
    public string ToolName { get; set; } = "";
    public string ToolArgs { get; set; } = "";
    public bool IsFinal { get; set; }
    public bool IsError { get; set; }
    public DateTimeOffset Timestamp { get; set; }
}

public delegate Task<AgentOutput> AgentExecutor(Context ctx, AgentInput input);

/// <summary>An agent aspect: ordered (lower first), copied per agent with <see cref="New"/>, and applied where <see cref="PointCut"/> holds.</summary>
public interface IAgentAspect
{
    int Order { get; }
    IAgentAspect New();
    bool PointCut(Context ctx, AgentPoint point);
}

public interface IAgentStartAspect : IAgentAspect { Task<AgentInput> OnStartAsync(Context ctx, AgentPoint point, AgentInput input); }
/// <summary>Runs last, success or not; exceptions are logged and ignored.</summary>
public interface IAgentCompletedAspect : IAgentAspect { Task OnCompletedAsync(Context ctx, AgentPoint point, AgentOutput output); }
public interface IAgentBeforeAspect : IAgentAspect { Task<AgentInput> BeforeAsync(Context ctx, AgentPoint point, AgentInput input); }
/// <summary>An exception is logged and the output kept.</summary>
public interface IAgentAfterAspect : IAgentAspect { Task<AgentOutput> AfterAsync(Context ctx, AgentPoint point, AgentOutput output); }
public interface IAgentAroundAspect : IAgentAspect { Task<AgentOutput> AroundAsync(Context ctx, AgentPoint point, AgentInput input, AgentExecutor next); }
public interface IMessageBeforeAspect : IAgentAspect { Task<List<LlmMessage>> BeforeLlmAsync(Context ctx, AgentPoint point, List<LlmMessage> messages); }
public interface IMessageAfterAspect : IAgentAspect { Task<LlmMessage> AfterLlmAsync(Context ctx, AgentPoint point, LlmMessage response); }
public interface IStreamChunkAspect : IAgentAspect { Task OnChunkAsync(Context ctx, AgentPoint point, StreamChunk chunk); }
/// <summary>An exception blocks the call.</summary>
public interface IToolCallBeforeAspect : IAgentAspect { Task<ToolCallInfo> BeforeToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call); }
public interface IToolCallAfterAspect : IAgentAspect { Task AfterToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call, ToolCallResult result); }

/// <summary>Holds an agent's aspects sorted by order and runs them per join point (Go: aspect.AspectManager).</summary>
public sealed class AspectManager(ILogger? logger = null)
{
    private static readonly ContextKey<AspectManager> Key = new("aspectManager");
    private readonly Lock _lock = new();
    private IAgentAspect[] _aspects = [];

    public static Context With(Context ctx, AspectManager m) => Key.With(ctx, m);
    public static AspectManager? Of(Context ctx) => Key.Get(ctx);

    public void Register(params IEnumerable<IAgentAspect> aspects)
    {
        lock (_lock) _aspects = [.. _aspects.Concat(aspects).OrderBy(a => a.Order)];
    }

    public bool HasAspects => _aspects.Length > 0;
    public IReadOnlyList<IAgentAspect> Aspects => _aspects;

    private IEnumerable<T> Applicable<T>(Context ctx, AgentPoint point) where T : IAgentAspect =>
        _aspects.OfType<T>().Where(a => a.PointCut(ctx, point));

    public async Task<AgentInput> ExecuteStartAsync(Context ctx, AgentPoint point, AgentInput input)
    {
        foreach (var a in Applicable<IAgentStartAspect>(ctx, point)) input = await a.OnStartAsync(ctx, point, input).ConfigureAwait(false);
        return input;
    }

    public async Task<AgentInput> ExecuteBeforeAsync(Context ctx, AgentPoint point, AgentInput input)
    {
        foreach (var a in Applicable<IAgentBeforeAspect>(ctx, point)) input = await a.BeforeAsync(ctx, point, input).ConfigureAwait(false);
        return input;
    }

    /// <summary>The first around aspect is outermost; each decides whether to call the next.</summary>
    public Task<AgentOutput> ExecuteAroundAsync(Context ctx, AgentPoint point, AgentInput input, AgentExecutor executor)
    {
        var next = executor;
        foreach (var a in _aspects.OfType<IAgentAroundAspect>().Reverse())
        {
            var inner = next;
            next = (c, i) => a.PointCut(c, point) ? a.AroundAsync(c, point, i, inner) : inner(c, i);
        }
        return next(ctx, input);
    }

    public async Task<AgentOutput> ExecuteAfterAsync(Context ctx, AgentPoint point, AgentOutput output)
    {
        foreach (var a in Applicable<IAgentAfterAspect>(ctx, point))
        {
            try { output = await a.AfterAsync(ctx, point, output).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { logger?.Warn($"[AspectManager] After aspect error: {e.Message}"); }
        }
        return output;
    }

    public async Task ExecuteCompletedAsync(Context ctx, AgentPoint point, AgentOutput output)
    {
        foreach (var a in Applicable<IAgentCompletedAspect>(ctx, point))
        {
            try { await a.OnCompletedAsync(ctx, point, output).ConfigureAwait(false); }
            catch (Exception e) { logger?.Warn($"[AspectManager] panic in OnCompleted: {e.Message}"); }
        }
    }

    public async Task<List<LlmMessage>> ExecuteMessageBeforeAsync(Context ctx, AgentPoint point, List<LlmMessage> messages)
    {
        foreach (var a in Applicable<IMessageBeforeAspect>(ctx, point)) messages = await a.BeforeLlmAsync(ctx, point, messages).ConfigureAwait(false);
        return messages;
    }

    public async Task<LlmMessage> ExecuteMessageAfterAsync(Context ctx, AgentPoint point, LlmMessage response)
    {
        foreach (var a in Applicable<IMessageAfterAspect>(ctx, point))
        {
            try { response = await a.AfterLlmAsync(ctx, point, response).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { logger?.Warn($"[AspectManager] MessageAfter aspect error: {e.Message}"); }
        }
        return response;
    }

    public async Task ExecuteStreamChunkAsync(Context ctx, AgentPoint point, StreamChunk chunk)
    {
        foreach (var a in Applicable<IStreamChunkAspect>(ctx, point)) await a.OnChunkAsync(ctx, point, chunk).ConfigureAwait(false);
    }

    public async Task<ToolCallInfo> ExecuteToolCallBeforeAsync(Context ctx, AgentPoint point, ToolCallInfo call)
    {
        foreach (var a in Applicable<IToolCallBeforeAspect>(ctx, point)) call = await a.BeforeToolCallAsync(ctx, point, call).ConfigureAwait(false);
        return call;
    }

    public async Task ExecuteToolCallAfterAsync(Context ctx, AgentPoint point, ToolCallInfo call, ToolCallResult result)
    {
        foreach (var a in Applicable<IToolCallAfterAspect>(ctx, point))
        {
            try { await a.AfterToolCallAsync(ctx, point, call, result).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { logger?.Debug($"[AspectManager] AfterToolCall aspect error: {e.Message}"); }
        }
    }
}

/// <summary>Aspects every new agent gets a copy of (Go: aspect.RegisterAspect).</summary>
public static class AspectRegistry
{
    private static readonly ConcurrentDictionary<string, IAgentAspect> Aspects = new();
    public static void Register(string name, IAgentAspect aspect) => Aspects[name] = aspect;
    public static void Unregister(string name) => Aspects.TryRemove(name, out _);
    public static bool Has(string name) => Aspects.ContainsKey(name);
    public static List<IAgentAspect> Global() => [.. Aspects.Values];
    public static void Clear() => Aspects.Clear();
}

/// <summary>Collects the tool calls of one run (Go: aspect.ToolCallsCollector).</summary>
public sealed class ToolCallsCollector
{
    private static readonly ContextKey<ToolCallsCollector> Key = new("toolCalls");
    private readonly Lock _lock = new();
    private readonly List<ToolCallResult> _calls = [];

    public static Context With(Context ctx, ToolCallsCollector c) => Key.With(ctx, c);
    public static ToolCallsCollector? Of(Context ctx) => Key.Get(ctx);
    public static void AddTo(Context ctx, ToolCallResult r) => Of(ctx)?.Add(r);
    public static List<ToolCallResult> From(Context ctx) => Of(ctx)?.Get() ?? [];

    public void Add(ToolCallResult r) { lock (_lock) _calls.Add(r); }
    public List<ToolCallResult> Get() { lock (_lock) return [.. _calls]; }
}

/// <summary>Metadata keys the agent and session aspect read (Go aspect/metadata.go).</summary>
public static class AgentMeta
{
    public const string LoadHistory = "loadHistory", Channel = "im.channel", Platform = "im.platform", ScopeId = "scopeId", ChatId = "chatId",
        ImChatId = "im.chatId", ThreadId = "threadId", ImThreadId = "im.threadId", UserId = "userId", ImUserId = "im.userId",
        ImSenderId = "im.senderId", SessionModel = "session_model", SessionExtraFields = "session_extra_fields";

    public static string ChannelOf(AgentPoint point, AgentInput input) =>
        First(input.Metadata.GetValueOrDefault(Channel), input.Metadata.GetValueOrDefault(Platform), point.Metadata.GetValueOrDefault(Channel), point.Metadata.GetValueOrDefault(Platform));

    public static string ChannelOf(AgentPoint point) => First(point.Metadata.GetValueOrDefault(Channel), point.Metadata.GetValueOrDefault(Platform));

    public static string ScopeIdOf(AgentPoint point, AgentInput input)
    {
        string? M(string k) => input.Metadata.GetValueOrDefault(k);
        return First(M(ScopeId), M(ChatId), M(ImChatId), M(ThreadId), M(ImThreadId), point.ThreadId, M(UserId), M(ImUserId), M(ImSenderId), point.UserId);
    }

    private static string First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "default";
}
