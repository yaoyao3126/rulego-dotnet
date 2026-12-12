using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RuleGo.AI.Aspects;
using SessionDefaults = RuleGo.AI.Session.SessionDefaults;
using RuleGo.AI.Settings;
using RuleGo.AI.Tools;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Agent;

/// <summary>Tool progress events for a streaming client (Go SSEEventType).</summary>
public static class SseEventTypes { public const string ToolStart = "tool_start", ToolResult = "tool_result", ToolError = "tool_error"; }

/// <summary>Receives tool progress: call id, tool name, event type, data, and the call's step index.</summary>
public delegate ValueTask SseCallback(string toolCallId, string toolName, string eventType, string data, int index);

/// <summary>Per-run values the tool wrapper reads from the context.</summary>
public static class AgentRunContext
{
    private static readonly ContextKey<SseCallback> SseKey = new("sseCallback");
    private static readonly ContextKey<StrongBox<int>> StepKey = new("stepCounter");
    private static readonly ContextKey<IRuleContext> RuleContextKey = new(AiKeys.ShareRuleContext);
    private static readonly ContextKey<Config> RuleConfigKey = new(AiKeys.RuleConfig);

    public static Context WithSse(Context ctx, SseCallback cb) => SseKey.With(ctx, cb);
    public static SseCallback? Sse(Context ctx) => SseKey.Get(ctx);
    public static Context WithStepCounter(Context ctx, StrongBox<int> counter) => StepKey.With(ctx, counter);
    public static StrongBox<int>? StepCounter(Context ctx) => StepKey.Get(ctx);
    public static Context WithRuleContext(Context ctx, IRuleContext rc) => RuleContextKey.With(ctx, rc);
    public static IRuleContext? RuleContext(Context ctx) => RuleContextKey.Get(ctx);
    public static Context WithRuleConfig(Context ctx, Config c) => RuleConfigKey.With(ctx, c);
    public static Config? RuleConfig(Context ctx) => RuleConfigKey.Get(ctx);
}

/// <summary>What the tool wrapper needs to know about its agent (Go ToolWrapOptions).</summary>
public sealed record ToolWrapOptions
{
    public string Name { get; init; } = "";
    public string AgentId { get; init; } = "";
    public string AgentName { get; init; } = "";
    public string ToolType { get; init; } = "";
    public string TargetId { get; init; } = "";
    public AspectManager? AspectManager { get; init; }
    public int MaxStep { get; init; }
    public int MaxToolOutputLength { get; init; }
    public ILogger? Logger { get; init; }
    public MetricsCollector? Metrics { get; init; }
}

/// <summary>
/// Wraps each agent tool (Go VisualToolWrapper): rejects unusable arguments, counts steps and warns near the limit, runs the tool-call
/// aspects, sends progress events, refuses calls the doom-loop detector flags, records metrics and the call, and truncates the output.
/// Failures become text for the model; the wrapper itself never throws.
/// </summary>
public sealed class VisualToolWrapper(IInvokableTool inner, ToolWrapOptions o) : IInvokableTool
{
    private const string Charset = "abcdefghijklmnopqrstuvwxyz0123456789";
    private int _calls;

    public IInvokableTool Inner => inner;
    public ToolInfo Info(Context ctx) => inner.Info(ctx);

    internal static string ShortId() => string.Create(6, 0, (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = Charset[Random.Shared.Next(Charset.Length)]; });

    /// <summary>At most <paramref name="max"/> characters (0 means 50000), with a note of the original byte length.</summary>
    public static string TruncateResult(string result, int max)
    {
        if (max <= 0) max = AiDefaults.MaxToolOutputLength;
        var runes = result.EnumerateRunes().Take(max + 1).ToList();
        if (runes.Count <= max) return result;
        var sb = new StringBuilder();
        foreach (var r in runes.Take(max)) sb.Append(r.ToString());
        return sb.Append($"...(truncated, original: {Encoding.UTF8.GetByteCount(result)} bytes)").ToString();
    }

    private static bool IsFailure(string result) =>
        result.StartsWith("Error:", StringComparison.Ordinal) || result.StartsWith("Tool execution failed", StringComparison.Ordinal);

    private static string Prefix(string warn, string result) => warn.Length == 0 ? result : warn + "\n\n" + result;

    private static string Preview(string s, int n) => s.Length > n ? s[..n] + "..." : s;

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        try { return await RunAsync(ctx, arguments).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            o.Logger?.Error($"[ToolCall] PANIC recovered tool={o.Name}: {e.Message}");
            return $"Error: tool {o.Name} panicked: {e.Message}";
        }
    }

    private async Task<string> RunAsync(Context ctx, string arguments)
    {
        if (!SessionDefaults.IsExecutableToolCallArgs(o.Name, arguments))
        {
            o.Logger?.Warn($"[ToolCall] SKIP tool={o.Name}, reason=blocked_invalid_arguments, args={arguments}");
            return $"Error: blocked_invalid_arguments - invalid or empty arguments for tool {o.Name}";
        }
        var (index, stepWarn) = (0, "");
        if (AgentRunContext.StepCounter(ctx) is { } counter)
        {
            var step = index = Interlocked.Increment(ref counter.Value);
            if (o.MaxStep > 0 && step >= o.MaxStep) o.Logger?.Warn($"react_agent: step {step}/{o.MaxStep} reached max step limit");
            else if (o.MaxStep > 0 && step >= o.MaxStep - 3)
            {
                o.Logger?.Info($"react_agent: step {step}/{o.MaxStep} approaching max step limit");
                stepWarn = $"⚠️步数将尽（{step}/{o.MaxStep}）：若主体产出已完成，请尽快写 run 记录 + 追加 MEMORY，避免步数耗尽丢失。\n";
            }
        }
        var callNum = Interlocked.Increment(ref _calls);
        var id = $"tool-{o.Name}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{callNum}-{ShortId()}";
        var start = DateTimeOffset.UtcNow;
        o.Logger?.Debug($"[ToolCall] START tool={o.Name}, toolType={o.ToolType}, targetId={o.TargetId}, args={Preview(arguments, 200)}");
        var sse = AgentRunContext.Sse(ctx);
        var emitter = Emitters.Of(ctx);
        var point = new AgentPoint { AgentId = o.AgentId, AgentName = o.AgentName, AgentType = "react_agent", ToolName = o.Name };
        var call = new ToolCallInfo { CallId = id, Name = o.Name, Arguments = arguments, ToolType = o.ToolType, TargetId = o.TargetId, StartTime = start };
        if (o.AspectManager is { } am)
        {
            try { call = await am.ExecuteToolCallBeforeAsync(ctx, point, call).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { return $"Tool call blocked by aspect: {e.Message}"; }
        }
        if (sse is not null)
        {
            var data = GoJson.Serialize(new Dict
            {
                ["toolCallId"] = id, ["toolCallName"] = o.Name, ["toolType"] = o.ToolType, ["targetId"] = o.TargetId,
                ["arguments"] = arguments, ["index"] = index, ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            await sse(id, o.Name, SseEventTypes.ToolStart, data, index).ConfigureAwait(false);
        }
        var inputTokens = TokenEstimator.Estimate(arguments);
        var detector = DoomLoopDetector.Of(ctx);
        if (detector is null) o.Logger?.Warn($"[DoomLoop] detector NOT in ctx, doom disabled (tool={o.Name})");
        if (detector?.BeforeCall(o.Name, arguments) is { Length: > 0 } block)
        {
            o.Logger?.Warn($"[DoomLoop] BLOCK tool={o.Name}: {block}");
            var blocked = $"Error: doom_loop_repeated - 工具 {o.Name} 本次调用被拒绝执行。{stepWarn + block}";
            detector.AfterCall(o.Name, arguments, true, "");
            var ms = (long)(DateTimeOffset.UtcNow - start).TotalMilliseconds;
            o.Metrics?.Record(o.Name, ms, inputTokens, TokenEstimator.Estimate(blocked), true);
            var br = new ToolCallResult { CallId = id, Name = o.Name, Arguments = arguments, Result = blocked, Error = new RuleGoException("doom_loop_repeated"), Duration = ms, EndTime = DateTimeOffset.UtcNow };
            if (o.AspectManager is { } am2) await am2.ExecuteToolCallAfterAsync(ctx, point, call, br).ConfigureAwait(false);
            ToolCallsCollector.AddTo(ctx, br);
            emitter?.EmitToolCallEnd(id);
            if (sse is not null)
            {
                await sse(id, o.Name, SseEventTypes.ToolError, "doom_loop_repeated", index).ConfigureAwait(false);
                await sse(id, o.Name, SseEventTypes.ToolResult, blocked, index).ConfigureAwait(false);
            }
            o.Logger?.Warn($"[ToolCall] BLOCKED tool={o.Name}, reason=doom_loop_repeated");
            return blocked;
        }
        string result = "";
        Exception? err = null;
        try { result = await inner.InvokeAsync(ctx, arguments).ConfigureAwait(false); }
        catch (Exception e) when (e is RuleGoException or OperationCanceledException or IOException or UnauthorizedAccessException or HttpRequestException) { err = e is OperationCanceledException ? ctx.Err ?? e : e; }
        var warn = detector?.AfterCall(o.Name, arguments, err is not null || IsFailure(result), result) ?? "";
        if (warn.Length > 0) o.Logger?.Warn($"[DoomLoop] {warn}");
        warn = stepWarn + warn;
        var duration = (long)(DateTimeOffset.UtcNow - start).TotalMilliseconds;
        o.Metrics?.Record(o.Name, duration, inputTokens, TokenEstimator.Estimate(result), err is not null);
        var cr = new ToolCallResult { CallId = id, Name = o.Name, Arguments = arguments, Result = result, Error = err, Duration = duration, EndTime = DateTimeOffset.UtcNow };
        o.Logger?.Debug(err is not null
            ? $"[ToolCall] ERROR tool={o.Name}, duration={duration}ms, error={err.Message}, result={Preview(result, 300)}"
            : $"[ToolCall] END tool={o.Name}, duration={duration}ms, resultLen={Encoding.UTF8.GetByteCount(result)}, result={Preview(result, 300)}");
        if (err is not null)
        {
            cr.Result = $"Tool execution failed: {err.Message}";
            if (o.AspectManager is { } am3) await am3.ExecuteToolCallAfterAsync(ctx, point, call, cr).ConfigureAwait(false);
            emitter?.EmitToolCallEnd(id);
            if (sse is not null)
            {
                await sse(id, o.Name, SseEventTypes.ToolError, err.Message, index).ConfigureAwait(false);
                await sse(id, o.Name, SseEventTypes.ToolResult, cr.Result, index).ConfigureAwait(false);
            }
            return Prefix(warn, cr.Result);
        }
        if (o.AspectManager is { } am4) await am4.ExecuteToolCallAfterAsync(ctx, point, call, cr).ConfigureAwait(false);
        ToolCallsCollector.AddTo(ctx, cr);
        emitter?.EmitToolCallEnd(id);
        if (sse is not null) await sse(id, o.Name, SseEventTypes.ToolResult, result, index).ConfigureAwait(false);
        return Prefix(warn, TruncateResult(result, o.MaxToolOutputLength));
    }
}

/// <summary>
/// Sends the stream's messages down the Stream relation in order from one consumer, so a slow client never blocks the model.
/// When the buffer stays full (at once, or after the block timeout in full retry mode) the upstream is aborted (Go StreamTellPipe).
/// </summary>
public sealed class StreamTellPipe
{
    public const int DefaultCapacity = 1024;
    public static readonly TimeSpan DefaultBlockTimeout = TimeSpan.FromSeconds(30);
    private readonly Channel<RuleMsg> _channel;
    private readonly Task _consumer;
    private readonly System.Action? _abort;
    private readonly TimeSpan _blockTimeout;
    private readonly ILogger? _logger;
    private int _aborted;

    public StreamTellPipe(IRuleContext ctx, int capacity, System.Action? abort, TimeSpan blockTimeout = default, ILogger? logger = null)
    {
        _channel = Channel.CreateBounded<RuleMsg>(new BoundedChannelOptions(capacity > 0 ? capacity : DefaultCapacity) { SingleReader = true });
        _abort = abort;
        _blockTimeout = blockTimeout;
        _logger = logger;
        _consumer = Task.Run(async () =>
        {
            await foreach (var m in _channel.Reader.ReadAllAsync().ConfigureAwait(false)) await ctx.TellNext(m, RelationTypes.Stream).ConfigureAwait(false);
        });
    }

    public bool Aborted => Volatile.Read(ref _aborted) == 1;

    public async ValueTask EnqueueAsync(RuleMsg msg)
    {
        if (_channel.Writer.TryWrite(msg)) return;
        if (_blockTimeout > TimeSpan.Zero)
        {
            using var cts = new CancellationTokenSource(_blockTimeout);
            try
            {
                await _channel.Writer.WriteAsync(msg, cts.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { }
            catch (ChannelClosedException) { return; }
        }
        Abort();
    }

    private void Abort()
    {
        if (Interlocked.Exchange(ref _aborted, 1) == 1) return;
        _logger?.Warn("[StreamTellPipe] buffer full (frontend slow/disconnected), aborting upstream stream");
        _abort?.Invoke();
    }

    /// <summary>Closes the queue and waits until everything queued has been sent.</summary>
    public Task WaitAsync()
    {
        _channel.Writer.TryComplete();
        return _consumer;
    }

    public void Close() => _channel.Writer.TryComplete();
}

/// <summary>Turns tool progress into Stream messages (data is a TOOL_CALL_START / TOOL_CALL_RESULT JSON object) when the message asks for streaming.</summary>
public sealed class SseHandler(IRuleContext ctx, RuleMsg msg) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private StreamTellPipe? _queue;
    public bool Enabled { get; } = msg.Metadata.GetValue(AiKeys.Stream) == AiKeys.ValueTrue;

    public void UseQueue(StreamTellPipe q) => _queue = q;
    public void Dispose() => _lock.Dispose();
    public SseCallback? Callback => Enabled ? SendAsync : null;

    internal static string BuildEventData(string id, string name, string type, string data, int index, long ts)
    {
        Dict e;
        switch (type)
        {
            case SseEventTypes.ToolStart:
                e = new() { ["type"] = AgentEventTypes.ToolCallStart, ["timestamp"] = ts, ["toolCallId"] = id, ["toolCallName"] = name, ["index"] = index };
                if (GoJson.TryParse(data, out var v) && v is Dict d)
                    foreach (var k in (string[])["arguments", "toolType", "targetId"])
                        if (d.TryGetValue(k, out var x)) e[k] = x;
                break;
            case SseEventTypes.ToolResult:
                e = new() { ["type"] = AgentEventTypes.ToolCallResult, ["timestamp"] = ts, ["toolCallId"] = id, ["toolCallName"] = name, ["content"] = data, ["index"] = index };
                break;
            case SseEventTypes.ToolError:
                e = new() { ["type"] = AgentEventTypes.ToolCallResult, ["timestamp"] = ts, ["toolCallId"] = id, ["toolCallName"] = name, ["content"] = data, ["error"] = true, ["index"] = index };
                break;
            default:
                return "null";
        }
        return GoJson.Serialize(e);
    }

    private async ValueTask SendAsync(string id, string name, string type, string data, int index)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var chunk = msg.Copy();
            chunk.DataType = DataTypes.Text;
            chunk.SetData(BuildEventData(id, name, type, data, index, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            chunk.Metadata.PutValue(AiKeys.Chunk, AiKeys.ValueTrue);
            chunk.Metadata.PutValue(AiKeys.ToolCall, AiKeys.ValueTrue);
            if (_queue is not null) await _queue.EnqueueAsync(chunk).ConfigureAwait(false);
            else await ctx.TellNext(chunk, RelationTypes.Stream).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }
}
