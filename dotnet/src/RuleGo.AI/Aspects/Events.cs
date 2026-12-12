using RuleGo.AI.Utils;
namespace RuleGo.AI.Aspects;

/// <summary>AG-UI event types the agent emits for visualization (Go aspect/events.go).</summary>
public static class AgentEventTypes
{
    public const string RunStarted = "RUN_STARTED", RunFinished = "RUN_FINISHED", RunError = "RUN_ERROR", StepStarted = "STEP_STARTED",
        StepFinished = "STEP_FINISHED", TextMessageStart = "TEXT_MESSAGE_START", TextMessageContent = "TEXT_MESSAGE_CONTENT",
        TextMessageEnd = "TEXT_MESSAGE_END", ToolCallStart = "TOOL_CALL_START", ToolCallArgs = "TOOL_CALL_ARGS", ToolCallEnd = "TOOL_CALL_END",
        ToolCallResult = "TOOL_CALL_RESULT", ThinkingStart = "THINKING_START", ThinkingEnd = "THINKING_END",
        ThinkingTextMessageStart = "THINKING_TEXT_MESSAGE_START", ThinkingTextMessageContent = "THINKING_TEXT_MESSAGE_CONTENT",
        ThinkingTextMessageEnd = "THINKING_TEXT_MESSAGE_END", StateSnapshot = "STATE_SNAPSHOT", StateDelta = "STATE_DELTA",
        MessagesSnapshot = "MESSAGES_SNAPSHOT";
}

public sealed record JsonPatchOperation(string Op, string Path, object? Value = null, string From = "");

/// <summary>Receives an agent run's events; the host turns them into SSE frames or similar (Go: aspect.EventEmitter).</summary>
public interface IEventEmitter
{
    void EmitRunStarted(string threadId, string runId, string parentRunId, Dict? input);
    void EmitRunFinished(string threadId, string runId, object? result);
    void EmitRunError(string message, string code);
    void EmitStepStarted(string stepName);
    void EmitStepFinished(string stepName);
    void EmitTextMessageStart(string messageId, string role);
    void EmitTextMessageContent(string messageId, string delta);
    void EmitTextMessageEnd(string messageId);
    void EmitToolCallStart(string toolCallId, string toolCallName, string toolType, string targetId, string parentMessageId);
    void EmitToolCallArgs(string toolCallId, string delta);
    void EmitToolCallEnd(string toolCallId);
    void EmitToolCallResult(string toolCallId, string content, string messageId);
    void EmitThinkingStart();
    void EmitThinkingContent(string messageId, string delta);
    void EmitThinkingEnd();
    void EmitStateSnapshot(object? snapshot);
    void EmitStateDelta(IReadOnlyList<JsonPatchOperation> delta);
}

/// <summary>
/// An emitter that renders each event as the Go JSON object (type, timestamp and the event's fields, empty optional fields left out)
/// and hands it to a sink, for hosts that forward events as SSE data.
/// </summary>
public sealed class JsonEventEmitter(Action<Dict> sink) : IEventEmitter
{
    public Func<long> Now { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void Emit(string type, params (string Key, object? Value, bool Omit)[] fields)
    {
        var e = new Dict { ["type"] = type, ["timestamp"] = Now() };
        foreach (var (k, v, omit) in fields)
            if (!omit || v is not (null or "")) e[k] = v;
        sink(e);
    }

    public void EmitRunStarted(string threadId, string runId, string parentRunId, Dict? input) =>
        Emit(AgentEventTypes.RunStarted, ("threadId", threadId, false), ("runId", runId, false), ("parentRunId", parentRunId, true), ("input", input is { Count: > 0 } ? input : null, true));
    public void EmitRunFinished(string threadId, string runId, object? result) =>
        Emit(AgentEventTypes.RunFinished, ("threadId", threadId, false), ("runId", runId, false), ("result", result, true));
    public void EmitRunError(string message, string code) => Emit(AgentEventTypes.RunError, ("message", message, false), ("code", code, true));
    public void EmitStepStarted(string stepName) => Emit(AgentEventTypes.StepStarted, ("stepName", stepName, false));
    public void EmitStepFinished(string stepName) => Emit(AgentEventTypes.StepFinished, ("stepName", stepName, false));
    public void EmitTextMessageStart(string messageId, string role) => Emit(AgentEventTypes.TextMessageStart, ("messageId", messageId, false), ("role", role, false));
    public void EmitTextMessageContent(string messageId, string delta) => Emit(AgentEventTypes.TextMessageContent, ("messageId", messageId, false), ("delta", delta, false));
    public void EmitTextMessageEnd(string messageId) => Emit(AgentEventTypes.TextMessageEnd, ("messageId", messageId, false));
    public void EmitToolCallStart(string toolCallId, string toolCallName, string toolType, string targetId, string parentMessageId) =>
        Emit(AgentEventTypes.ToolCallStart, ("toolCallId", toolCallId, false), ("toolCallName", toolCallName, false), ("toolType", toolType, true), ("targetId", targetId, true), ("parentMessageId", parentMessageId, true));
    public void EmitToolCallArgs(string toolCallId, string delta) => Emit(AgentEventTypes.ToolCallArgs, ("toolCallId", toolCallId, false), ("delta", delta, false));
    public void EmitToolCallEnd(string toolCallId) => Emit(AgentEventTypes.ToolCallEnd, ("toolCallId", toolCallId, false));
    public void EmitToolCallResult(string toolCallId, string content, string messageId) =>
        Emit(AgentEventTypes.ToolCallResult, ("toolCallId", toolCallId, false), ("content", content, false), ("messageId", messageId, true));
    public void EmitThinkingStart() => Emit(AgentEventTypes.ThinkingStart);
    public void EmitThinkingContent(string messageId, string delta) => Emit(AgentEventTypes.ThinkingTextMessageContent, ("messageId", messageId, false), ("delta", delta, false));
    public void EmitThinkingEnd() => Emit(AgentEventTypes.ThinkingEnd);
    public void EmitStateSnapshot(object? snapshot) => Emit(AgentEventTypes.StateSnapshot, ("snapshot", snapshot, false));
    public void EmitStateDelta(IReadOnlyList<JsonPatchOperation> delta) => Emit(AgentEventTypes.StateDelta, ("delta", delta.Select(d =>
    {
        var m = new Dict { ["op"] = d.Op, ["path"] = d.Path };
        if (d.Value is not null) m["value"] = d.Value;
        if (d.From.Length > 0) m["from"] = d.From;
        return (object?)m;
    }).ToList(), false));
}

/// <summary>The emitter of a run, from the context or else registered for the chain (Go: aspect emitter registry).</summary>
public static class Emitters
{
    private static readonly ContextKey<IEventEmitter> Key = new("emitter");
    private static readonly ContextKey<string> MessageIdKey = new("messageId");
    private static readonly ConcurrentDictionary<string, IEventEmitter> Registry = new();

    public static void Register(string chainId, IEventEmitter emitter) => Registry[chainId] = emitter;
    public static void Unregister(string chainId) => Registry.TryRemove(chainId, out _);
    public static IEventEmitter? FromRegistry(string chainId) => Registry.GetValueOrDefault(chainId);

    public static Context With(Context ctx, IEventEmitter emitter) => Key.With(ctx, emitter);
    public static IEventEmitter? Of(Context ctx) => Key.Get(ctx);
    public static IEventEmitter? OfOrRegistered(Context ctx, string chainId) => Of(ctx) ?? FromRegistry(chainId);

    public static Context WithMessageId(Context ctx, string id) => MessageIdKey.With(ctx, id);
    public static string MessageId(Context ctx) => MessageIdKey.Get(ctx) ?? "";
}

/// <summary>Where a message came from in an IM channel, kept per session so replies can be routed (Go aspect/channel_context.go).</summary>
public sealed class ChannelContext
{
    public const string Feishu = "feishu", DingTalk = "dingtalk", WeCom = "wecom", Slack = "slack", Discord = "discord", Telegram = "telegram",
        Api = "api", Cli = "cli", Web = "web", Unknown = "unknown";
    private static readonly ContextKey<ChannelContext> Key = new("channelContext");
    private static readonly ContextKey<IChannelContextManager> ManagerKey = new("channelContextManager");

    [JsonName("type")] public string Type { get; set; } = "";
    [JsonName("platform")] public string Platform { get; set; } = "";
    [JsonName("timestamp")] public long Timestamp { get; set; }
    [JsonName("chatId"), OmitEmpty] public string ChatId { get; set; } = "";
    [JsonName("chatType"), OmitEmpty] public string ChatType { get; set; } = "";
    [JsonName("threadId"), OmitEmpty] public string ThreadId { get; set; } = "";
    [JsonName("messageId"), OmitEmpty] public string MessageId { get; set; } = "";
    [JsonName("userId"), OmitEmpty] public string UserId { get; set; } = "";
    [JsonName("openId"), OmitEmpty] public string OpenId { get; set; } = "";
    [JsonName("unionId"), OmitEmpty] public string UnionId { get; set; } = "";
    [JsonName("userName"), OmitEmpty] public string UserName { get; set; } = "";
    [JsonName("userEmail"), OmitEmpty] public string UserEmail { get; set; } = "";
    [JsonName("botId"), OmitEmpty] public string BotId { get; set; } = "";
    [JsonName("tenantKey"), OmitEmpty] public string TenantKey { get; set; } = "";
    [JsonName("corpId"), OmitEmpty] public string CorpId { get; set; } = "";
    [JsonName("rootId"), OmitEmpty] public string RootId { get; set; } = "";
    [JsonName("parentId"), OmitEmpty] public string ParentId { get; set; } = "";
    [JsonName("extensions"), OmitEmpty] public Dictionary<string, string>? Extensions { get; set; }

    public string ToJson() => GoJson.Serialize(this);

    public Dictionary<string, string> ToMetadata()
    {
        var m = new Dictionary<string, string>();
        void Put(string k, string v) { if (v.Length > 0) m[k] = v; }
        Put("im.platform", Type); Put("im.chatId", ChatId); Put("im.chatType", ChatType); Put("im.msgId", MessageId); Put("im.userId", UserId);
        Put("im.openId", OpenId); Put("im.unionId", UnionId); Put("im.senderName", UserName); Put("im.botId", BotId); Put("im.tenantKey", TenantKey);
        Put("im.corpId", CorpId); Put("im.rootId", RootId); Put("im.parentId", ParentId);
        foreach (var (k, v) in Extensions ?? []) m[k] = v;
        return m;
    }

    public bool IsGroup => ChatType == "group";
    public bool IsP2P => ChatType == "p2p";
    public bool CanReply => ChatId.Length > 0;

    public static Context With(Context ctx, ChannelContext c) => Key.With(ctx, c);
    public static ChannelContext? Of(Context ctx) => Key.Get(ctx);

    /// <summary>Used when the context carries no manager; in memory by default.</summary>
    public static IChannelContextManager GlobalManager { get; set; } = new MemoryChannelContextManager();
    public static Context WithManager(Context ctx, IChannelContextManager m) => ManagerKey.With(ctx, m);
    public static IChannelContextManager ManagerOf(Context ctx) => ManagerKey.Get(ctx) ?? GlobalManager;
    public static void Save(Context ctx, string sessionKey, ChannelContext c) => ManagerOf(ctx).Save(sessionKey, c);
    public static ChannelContext? Load(Context ctx, string sessionKey) => ManagerOf(ctx).Get(sessionKey);
}

public interface IChannelContextManager
{
    void Save(string sessionKey, ChannelContext c);
    ChannelContext? Get(string sessionKey);
    void Delete(string sessionKey);
}

public sealed class MemoryChannelContextManager : IChannelContextManager
{
    private readonly ConcurrentDictionary<string, ChannelContext> _contexts = new();
    public void Save(string sessionKey, ChannelContext c) { c.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); _contexts[sessionKey] = c; }
    public ChannelContext? Get(string sessionKey) => _contexts.GetValueOrDefault(sessionKey);
    public void Delete(string sessionKey) => _contexts.TryRemove(sessionKey, out _);
}
