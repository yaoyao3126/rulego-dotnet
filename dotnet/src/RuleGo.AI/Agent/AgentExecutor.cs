using System.Diagnostics;
using RuleGo.AI.Aspects;
using RuleGo.AI.Llm;
using RuleGo.AI.Settings;
namespace RuleGo.AI.Agent;

public sealed record ExecuteOptions(string ChainId, string AgentName, RuleMsg Msg, string SessionKey);

/// <summary>Runs an agent call through its aspects: start, before, around (the model), after, completed (Go AgentAspectExecutor).</summary>
public sealed class AgentAspectExecutor
{
    private readonly ILogger? _logger;
    public AspectManager Manager { get; }
    /// <summary>Set when the agent has tools: a stream that slipped tool calls through as text switches it to drain and is run again.</summary>
    public StreamCheckState? StreamCheck { get; set; }

    /// <summary>A manager holding a fresh copy of every globally registered aspect.</summary>
    public AgentAspectExecutor(ILogger? logger)
    {
        _logger = logger;
        Manager = new AspectManager(logger);
        Manager.Register(AspectRegistry.Global().Select(a => a.New()));
    }

    private static AgentPoint Point(ExecuteOptions o)
    {
        var p = new AgentPoint { AgentId = o.ChainId, AgentName = o.AgentName, AgentType = "agent", ThreadId = o.ChainId, UserId = o.Msg.Metadata.GetValue("userId") };
        foreach (var (k, v) in o.Msg.Metadata.Values()) p.Metadata[k] = v;
        return p;
    }

    /// <summary>System message (the input's prompt, else its system messages, else the current ones), then history, then the current non-system messages.</summary>
    internal static List<LlmMessage> MergeMessages(AgentInput input, List<LlmMessage> current)
    {
        var merged = new List<LlmMessage>();
        if (input.SystemPrompt.Length > 0) merged.Add(LlmMessage.System(input.SystemPrompt));
        else merged.AddRange((input.Messages.Count > 0 ? input.Messages : current).Where(m => m.Role == Roles.System));
        merged.AddRange(input.HistoryMessages);
        merged.AddRange(current.Where(m => m.Role != Roles.System));
        return merged.Count == 0 ? current : merged;
    }

    private void LogLatestUser(List<LlmMessage> messages)
    {
        if (_logger is null || messages.LastOrDefault(m => m.Role == Roles.User) is not { } m) return;
        var images = m.Parts?.Count(p => p.Type == LlmPart.ImageType) ?? 0;
        var text = m.Text;
        var preview = text.Length > 200 ? text[..200] + "..." : text;
        _logger.Debug(images > 0 ? $"[Agent] Latest user message (multimodal): textLen={Encoding.UTF8.GetByteCount(text)}, images={images}, text={preview}" : $"[Agent] Latest user message: {preview}");
    }

    private async Task<(AgentPoint Point, AgentInput Input, List<LlmMessage> Merged, Context Ctx)> PrepareAsync(Context ctx, ExecuteOptions o, AgentInput input, List<LlmMessage> messages)
    {
        var point = Point(o);
        ctx = ToolCallsCollector.With(ctx, new ToolCallsCollector());
        try
        {
            input = await Manager.ExecuteStartAsync(ctx, point, input).ConfigureAwait(false);
            input = await Manager.ExecuteBeforeAsync(ctx, point, input).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await Manager.ExecuteCompletedAsync(ctx, point, new AgentOutput { Error = e }).ConfigureAwait(false);
            throw;
        }
        var merged = MergeMessages(input, messages);
        LogLatestUser(merged);
        return (point, input, merged, ctx);
    }

    private static AgentOutput Output(Context ctx, string content, LlmUsage? usage, AgentInput input, long startTs) => new()
    {
        Content = content,
        OriginalMessages = input.OriginalMessages,
        Duration = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds,
        SessionKey = input.SessionKey,
        TokenUsage = TokenUsage.From(usage),
        ToolCalls = ToolCallsCollector.From(ctx),
    };

    public async Task<AgentOutput> ExecuteSyncAsync(Context ctx, ExecuteOptions o, AgentInput input, List<LlmMessage> messages,
        Func<Context, List<LlmMessage>, Task<ModelReply>> executor)
    {
        var start = Stopwatch.GetTimestamp();
        var (point, prepared, merged, runCtx) = await PrepareAsync(ctx, o, input, messages).ConfigureAwait(false);
        AgentOutput output;
        try
        {
            output = await Manager.ExecuteAroundAsync(runCtx, point, prepared, async (c, i) =>
            {
                var reply = await executor(c, merged).ConfigureAwait(false);
                var result = Output(c, reply.Message.Content, reply.Usage, i, start);
                result.Messages = [reply.Message];
                return result;
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await Manager.ExecuteCompletedAsync(runCtx, point, new AgentOutput { Error = e }).ConfigureAwait(false);
            throw;
        }
        output = await Manager.ExecuteAfterAsync(runCtx, point, output).ConfigureAwait(false);
        output.IsSuccess = true;
        await Manager.ExecuteCompletedAsync(runCtx, point, output).ConfigureAwait(false);
        return output;
    }

    /// <summary>
    /// Streams the agent, passing each text or thinking piece to <paramref name="onChunk"/> (content, reasoning, isFirst). Returns the output
    /// and the error; on a mid-stream error both can be set. If the final reply carried tool calls as text and the check was not drain,
    /// the check escalates to drain and the turn runs once more (its text is appended).
    /// </summary>
    public async Task<(AgentOutput? Output, Exception? Error)> ExecuteStreamAsync(Context ctx, ExecuteOptions o, AgentInput input, List<LlmMessage> messages,
        Func<Context, List<LlmMessage>, Func<AgentChunk, ValueTask>, Task> streamExecutor, Func<string, string, bool, ValueTask>? onChunk)
    {
        var start = Stopwatch.GetTimestamp();
        var (point, prepared, merged, runCtx) = await PrepareAsync(ctx, o, input, messages).ConfigureAwait(false);
        AgentOutput? partial = null;
        AgentOutput output;
        try
        {
            output = await Manager.ExecuteAroundAsync(runCtx, point, prepared, async (c, i) =>
            {
                var startMode = StreamCheck?.Mode ?? "";
                var full = new StringBuilder();
                LlmUsage? usage = null;
                Exception? streamErr = null;
                var (count, sawToolCalls, guardTripped) = (0, false, false);
                // An error before anything was delivered is the agent failing (rethrown); after that it is a broken stream (kept with the output).
                async Task ConsumeAsync()
                {
                    var delivered = false;
                    try
                    {
                        await streamExecutor(c, merged, async chunk =>
                        {
                            delivered = true;
                            if (chunk.Usage is not null) usage = chunk.Usage;
                            if (chunk.HasToolCalls) sawToolCalls = true;
                            if (chunk.Content.Length > 0 || chunk.Reasoning.Length > 0)
                            {
                                count++;
                                full.Append(chunk.Content);
                                await Manager.ExecuteStreamChunkAsync(c, point, new StreamChunk { Content = chunk.Content, Timestamp = DateTimeOffset.UtcNow }).ConfigureAwait(false);
                                if (onChunk is not null) await onChunk(chunk.Content, chunk.Reasoning, count == 1).ConfigureAwait(false);
                            }
                            if (count > AiDefaults.MaxStreamChunks)
                            {
                                guardTripped = true;
                                _logger?.Warn($"[ExecuteStream] MaxStreamChunks ({AiDefaults.MaxStreamChunks}) exceeded, stopping stream");
                                throw new ReactAgent.StreamGuardException();
                            }
                        }).ConfigureAwait(false);
                    }
                    catch (ReactAgent.StreamGuardException) { }
                    catch (Exception e) when (delivered)
                    {
                        streamErr = e;
                        _logger?.Warn($"[ExecuteStream] Stream ended with error: {e.Message}, total chunks: {count}, content length: {Encoding.UTF8.GetByteCount(full.ToString())}");
                    }
                }
                await ConsumeAsync().ConfigureAwait(false);
                if (sawToolCalls && streamErr is null && StreamCheck is not null && startMode != StreamCheckModes.Drain)
                {
                    var (from, changed) = StreamCheck.Escalate();
                    if (changed) _logger?.Warn($"[ExecuteStream] tool calls were routed as plain text, check mode auto-switched {from} -> drain");
                    if (guardTripped) _logger?.Warn("[ExecuteStream] skip drain-mode retry for this turn: stream exceeded MaxStreamChunks");
                    else
                    {
                        try { await ConsumeAsync().ConfigureAwait(false); }
                        catch (Exception e) when (e is not OperationCanceledException) { _logger?.Warn($"[ExecuteStream] drain-mode retry failed: {e.Message}"); }
                    }
                }
                else if (sawToolCalls && streamErr is null)
                    _logger?.Warn(startMode == StreamCheckModes.Drain
                        ? "[ExecuteStream] tool calls were routed as plain text and not executed, check mode is drain: the stream may have exceeded MaxStreamChunks"
                        : "[ExecuteStream] tool calls were routed as plain text and not executed, no check state attached");
                var result = Output(c, full.ToString(), usage, i, start);
                if (streamErr is null) return result;
                result.Error = streamErr;
                partial = result;
                throw streamErr;
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            var failed = partial ?? new AgentOutput();
            failed.Error = e;
            await Manager.ExecuteCompletedAsync(runCtx, point, failed).ConfigureAwait(false);
            return (partial, e);
        }
        output = await Manager.ExecuteAfterAsync(runCtx, point, output).ConfigureAwait(false);
        output.IsSuccess = true;
        await Manager.ExecuteCompletedAsync(runCtx, point, output).ConfigureAwait(false);
        return (output, null);
    }
}
