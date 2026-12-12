using RuleGo.AI.Llm;
using RuleGo.AI.Utils;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Aspects;

/// <summary>Logs run start/end, chunks and tool calls at debug level; applies only with a logger (Go: builtin.LoggingAspect, order 200).</summary>
public sealed class LoggingAspect(ILogger? logger, int order = 200) : IAgentStartAspect, IAgentCompletedAspect, IStreamChunkAspect, IToolCallBeforeAspect, IToolCallAfterAspect
{
    public int Order => order;
    public IAgentAspect New() => new LoggingAspect(logger, order);
    public bool PointCut(Context ctx, AgentPoint point) => logger is not null;
    private void Log(string m) => logger?.Debug(m);

    public Task<AgentInput> OnStartAsync(Context ctx, AgentPoint point, AgentInput input)
    {
        Log($"[Aspect:OnStart] Agent={point.AgentName} Type={point.AgentType} ThreadId={point.ThreadId} UserId={point.UserId}");
        var n = input.Messages.Count;
        Log(input.HistoryMessages.Count > 0
            ? $"[Aspect:OnStart] Messages={n + input.HistoryMessages.Count} (History={input.HistoryMessages.Count}, Current={n})"
            : $"[Aspect:OnStart] Messages={n}");
        return Task.FromResult(input);
    }

    public Task OnCompletedAsync(Context ctx, AgentPoint point, AgentOutput output)
    {
        var u = output.TokenUsage;
        Log(output.Error is { } e
            ? $"[Aspect:OnCompleted] Agent={point.AgentName} FAILED: {e.Message}"
            : $"[Aspect:OnCompleted] Agent={point.AgentName} SUCCESS Duration={output.Duration}ms Tokens={u.PromptTokens}/{u.CompletionTokens}/{u.TotalTokens}");
        if (output.ToolCalls.Count > 0)
        {
            Log($"[Aspect:OnCompleted] ToolCalls={output.ToolCalls.Count}");
            foreach (var tc in output.ToolCalls)
                Log(tc.Error is { } te ? $"[Aspect:OnCompleted]   - Tool={tc.Name} ERROR: {te.Message}" : $"[Aspect:OnCompleted]   - Tool={tc.Name} Duration={tc.Duration}ms");
        }
        return Task.CompletedTask;
    }

    public Task OnChunkAsync(Context ctx, AgentPoint point, StreamChunk chunk)
    {
        if (chunk.IsToolCall) Log($"[Aspect:OnChunk] ToolCall ToolName={chunk.ToolName}");
        else if (chunk.IsError) Log($"[Aspect:OnChunk] ERROR: {chunk.Content}");
        return Task.CompletedTask;
    }

    public Task<ToolCallInfo> BeforeToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call)
    {
        Log($"[Aspect:BeforeToolCall] Tool={call.Name} CallId={call.CallId} Args={Utf8Text.Truncate(call.Arguments, 200)}");
        return Task.FromResult(call);
    }

    public Task AfterToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call, ToolCallResult result)
    {
        Log(result.Error is { } e
            ? $"[Aspect:AfterToolCall] Tool={result.Name} CallId={result.CallId} ERROR: {e.Message}"
            : $"[Aspect:AfterToolCall] Tool={result.Name} CallId={result.CallId} Duration={result.Duration}ms Result={Utf8Text.Truncate(result.Result, 200)}");
        return Task.CompletedTask;
    }
}

/// <summary>Turns a run into AG-UI events on the run's emitter; applies only when one is found (Go: builtin.VizAspect, order 100).</summary>
public sealed class VizAspect(int order = 100) : IAgentStartAspect, IAgentCompletedAspect, IStreamChunkAspect, IToolCallBeforeAspect, IToolCallAfterAspect
{
    private const string MsgIdKey = "_viz_msg_id";
    public int Order => order;
    public IAgentAspect New() => new VizAspect(order);
    public bool PointCut(Context ctx, AgentPoint point) => Emitters.OfOrRegistered(ctx, point.AgentId) is not null;

    public Task<AgentInput> OnStartAsync(Context ctx, AgentPoint point, AgentInput input)
    {
        if (Emitters.OfOrRegistered(ctx, point.AgentId) is not { } em) return Task.FromResult(input);
        var threadId = point.ThreadId.Length > 0 ? point.ThreadId : input.Metadata.GetValueOrDefault("threadId", "");
        em.EmitRunStarted(threadId, $"agent_{point.AgentId}_{DateTime.UtcNow.Ticks * 100}", "",
            new Dict { ["agentName"] = point.AgentName, ["agentType"] = point.AgentType, ["agentId"] = point.AgentId });
        if (input.OriginalMessages.LastOrDefault(m => m.Role != Roles.System) is { } last)
        {
            var id = Guid.NewGuid().ToString();
            em.EmitTextMessageStart(id, last.Role.Length > 0 ? last.Role : Roles.User);
            em.EmitTextMessageContent(id, last.Content);
            em.EmitTextMessageEnd(id);
        }
        em.EmitStepStarted(point.AgentName);
        return Task.FromResult(input);
    }

    public Task OnCompletedAsync(Context ctx, AgentPoint point, AgentOutput output)
    {
        if (Emitters.OfOrRegistered(ctx, point.AgentId) is not { } em) return Task.CompletedTask;
        em.EmitStepFinished(point.AgentName);
        if (point.Metadata.GetValueOrDefault(MsgIdKey) is { Length: > 0 } msgId) em.EmitTextMessageEnd(msgId);
        else if (output.Content.Length > 0)
        {
            var id = Guid.NewGuid().ToString();
            em.EmitTextMessageStart(id, Roles.Assistant);
            em.EmitTextMessageContent(id, output.Content);
            em.EmitTextMessageEnd(id);
        }
        var meta = new Dict { ["result"] = output.Content };
        if (output.Duration > 0) meta["duration"] = output.Duration;
        var u = output.TokenUsage;
        if (u.TotalTokens > 0) meta["tokens"] = new Dict { ["prompt"] = u.PromptTokens, ["completion"] = u.CompletionTokens, ["total"] = u.TotalTokens };
        if (output.Error is { } e) em.EmitRunError(e.Message, "AGENT_ERROR");
        em.EmitRunFinished("", "", meta);
        return Task.CompletedTask;
    }

    public Task OnChunkAsync(Context ctx, AgentPoint point, StreamChunk chunk)
    {
        if (Emitters.OfOrRegistered(ctx, point.AgentId) is not { } em) return Task.CompletedTask;
        var started = false;
        var msgId = point.Metadata.GetOrAdd(MsgIdKey, _ => { started = true; return Guid.NewGuid().ToString(); });
        if (started) em.EmitTextMessageStart(msgId, Roles.Assistant);
        em.EmitTextMessageContent(msgId, chunk.Content);
        return Task.CompletedTask;
    }

    public Task<ToolCallInfo> BeforeToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call)
    {
        if (Emitters.OfOrRegistered(ctx, point.AgentId) is { } em)
        {
            em.EmitToolCallStart(call.CallId, call.Name, call.ToolType.Length > 0 ? call.ToolType : ToolTypeNames.Unknown, call.TargetId, point.Metadata.GetValueOrDefault(MsgIdKey, ""));
            em.EmitToolCallArgs(call.CallId, call.Arguments);
        }
        return Task.FromResult(call);
    }

    public Task AfterToolCallAsync(Context ctx, AgentPoint point, ToolCallInfo call, ToolCallResult result)
    {
        if (Emitters.OfOrRegistered(ctx, point.AgentId) is { } em)
        {
            em.EmitToolCallResult(call.CallId, result.Result, "");
            if (result.Error is { } e) em.EmitRunError(e.Message, "TOOL_ERROR");
        }
        return Task.CompletedTask;
    }
}
