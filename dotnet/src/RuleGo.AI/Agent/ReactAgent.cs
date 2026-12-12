using System.Diagnostics;
using RuleGo.AI.Llm;
using RuleGo.AI.Settings;
using RuleGo.AI.Tools;
namespace RuleGo.AI.Agent;

/// <summary>How a streamed model reply is checked for tool calls before it is released as the answer.</summary>
public static class StreamCheckModes
{
    /// <summary>Decide on the first text chunk.</summary>
    public const string FirstContent = "firstContent";
    /// <summary>Read the whole reply first.</summary>
    public const string Drain = "drain";
    /// <summary>Keep watching for 500ms after the first text chunk.</summary>
    public const string Window = "window";

    public static TimeSpan WindowDuration { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The configured mode, else window with tools and firstContent without.</summary>
    public static string Resolve(string configured, bool hasTools)
    {
        configured = configured.Trim();
        foreach (var m in (string[])[Drain, FirstContent, Window])
            if (string.Equals(configured, m, StringComparison.OrdinalIgnoreCase)) return m;
        return hasTools ? Window : FirstContent;
    }
}

/// <summary>An agent's current check mode; it only ever moves to drain, after tool calls slipped through as text.</summary>
public sealed class StreamCheckState(string mode)
{
    private string _mode = mode;
    public string Mode => Volatile.Read(ref _mode);

    /// <summary>Switches to drain; returns the previous mode and whether it changed.</summary>
    public (string From, bool Changed) Escalate()
    {
        var from = Interlocked.Exchange(ref _mode, StreamCheckModes.Drain);
        return (from, from != StreamCheckModes.Drain);
    }
}

/// <summary>A piece of the streamed answer. The last piece of a reply carries its usage.</summary>
public sealed record AgentChunk(string Content = "", string Reasoning = "", bool HasToolCalls = false, LlmUsage? Usage = null);

/// <summary>A tool the agent may call.</summary>
public sealed record AgentTool(ToolInfo Info, IInvokableTool Tool);

/// <summary>
/// The ReAct loop (Go: eino react.Agent as configured by agent.CreateReactAgent): call the model with the tools; while it asks for tools,
/// run them in parallel and call it again with the results. Graph steps alternate model and tools; running step N needs N &lt; maxStep.
/// Before each model call the history is rewritten (empty tool arguments become "{}", runs of identical calls are folded) and the
/// modifier, if any, adjusts a copy (the skill list in the system prompt).
/// </summary>
public sealed class ReactAgent
{
    private const string ModelNode = "chat", ToolsNode = "tools";
    private readonly AgentChatModel _model;
    private readonly Dictionary<string, AgentTool> _tools;
    private readonly List<LlmToolDefinition>? _definitions;
    private readonly int _maxStep;
    private readonly Func<Context, List<LlmMessage>, Task<List<LlmMessage>>>? _modifier;
    private readonly ILogger? _logger;

    public StreamCheckState CheckState { get; }

    public ReactAgent(AgentChatModel model, IReadOnlyList<AgentTool> tools, int maxStep, StreamCheckState? checkState = null,
        Func<Context, List<LlmMessage>, Task<List<LlmMessage>>>? modifier = null, ILogger? logger = null)
    {
        _model = model;
        _tools = [];
        foreach (var t in tools) _tools.TryAdd(t.Info.Name, t);
        _definitions = tools.Count == 0 ? null : [.. tools.Select(t => t.Info.ToDefinition())];
        _maxStep = maxStep > 0 ? maxStep : AiDefaults.MaxStep;
        CheckState = checkState ?? new StreamCheckState(StreamCheckModes.Resolve("", tools.Count > 0));
        _modifier = modifier;
        _logger = logger;
    }

    private void CheckStep(Context ctx, int step)
    {
        if (ctx.IsDone) throw new RuleGoException($"[GraphRunError] context has been canceled: {ctx.Err?.Message}");
        if (step >= _maxStep) throw new RuleGoException("[GraphRunError] exceeds max steps");
    }

    private static RuleGoException NodeError(string node, Exception e) =>
        new($"[NodeRunError] {e.Message}\n------------------------\nnode path: [{node}]", e);

    private async Task<List<LlmMessage>> PrepareAsync(Context ctx, List<LlmMessage> state)
    {
        var rewritten = DedupRepetitiveToolCalls(SanitizeToolCallArguments(state));
        state.Clear();
        state.AddRange(rewritten);
        return _modifier is null ? [.. state] : await _modifier(ctx, [.. state]).ConfigureAwait(false);
    }

    private static bool HasToolCalls(LlmMessage m) => m.ToolCalls?.Any(t => t.Name.Trim().Length > 0) == true;

    public async Task<ModelReply> GenerateAsync(Context ctx, List<LlmMessage> input)
    {
        var state = new List<LlmMessage>();
        var pending = input;
        for (var step = 0; ; step += 2)
        {
            CheckStep(ctx, step);
            state.AddRange(pending);
            var messages = await PrepareAsync(ctx, state).ConfigureAwait(false);
            ModelReply reply;
            try { reply = await _model.GenerateAsync(ctx, messages, _definitions).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { throw NodeError(ModelNode, e); }
            if (!HasToolCalls(reply.Message)) return reply;
            CheckStep(ctx, step + 1);
            state.Add(reply.Message);
            pending = await RunToolsAsync(ctx, reply.Message.ToolCalls!).ConfigureAwait(false);
        }
    }

    /// <summary>Streams the final reply to <paramref name="onChunk"/>; replies that turn out to call tools are not streamed.</summary>
    public async Task StreamAsync(Context ctx, List<LlmMessage> input, Func<AgentChunk, ValueTask> onChunk)
    {
        var state = new List<LlmMessage>();
        var pending = input;
        for (var step = 0; ; step += 2)
        {
            CheckStep(ctx, step);
            state.AddRange(pending);
            var messages = await PrepareAsync(ctx, state).ConfigureAwait(false);
            var call = new StreamedCall(this, onChunk);
            try { await call.RunAsync(ctx, messages).ConfigureAwait(false); }
            catch (Exception e) when (!call.Live && (e is not OperationCanceledException || !ctx.IsDone) && e is not StreamGuardException) { throw NodeError(ModelNode, e); }
            if (!call.IsTools) return;
            CheckStep(ctx, step + 1);
            var msg = LlmMessage.Assistant(call.Content.ToString(), call.Calls.Result());
            msg.ReasoningContent = call.Reasoning.ToString();
            state.Add(msg);
            pending = await RunToolsAsync(ctx, msg.ToolCalls!).ConfigureAwait(false);
        }
    }

    /// <summary>Thrown by a stream consumer to stop reading; not wrapped as a model error.</summary>
    public sealed class StreamGuardException() : Exception("stream guard tripped");

    /// <summary>One streamed model call and the tool-call check on it (Go createStreamToolCallChecker).</summary>
    private sealed class StreamedCall(ReactAgent agent, Func<AgentChunk, ValueTask> onChunk)
    {
        private readonly List<AgentChunk> _held = [];
        private readonly string _mode = agent.CheckState.Mode;
        private long _contentSince;
        private int _chunks;
        public bool Live { get; private set; }
        public bool IsTools { get; private set; }
        public StringBuilder Content { get; } = new();
        public StringBuilder Reasoning { get; } = new();
        public ToolCallAccumulator Calls { get; } = new();

        private async ValueTask GoLiveAsync()
        {
            Live = true;
            foreach (var c in _held) await onChunk(c).ConfigureAwait(false);
            _held.Clear();
        }

        public async Task RunAsync(Context ctx, List<LlmMessage> messages)
        {
            var result = await agent._model.StreamAsync(ctx, messages, agent._definitions, OnDeltaAsync).ConfigureAwait(false);
            if (!IsTools && !Live) await GoLiveAsync().ConfigureAwait(false);
            if (Live) await onChunk(new AgentChunk(Usage: result.Usage)).ConfigureAwait(false);
        }

        private async ValueTask OnDeltaAsync(StreamDelta d)
        {
            var hasCalls = d.ToolCalls?.Any(t => t.Name.Trim().Length > 0) == true;
            var chunk = new AgentChunk(d.Content, d.ReasoningContent, hasCalls);
            if (Live) { await onChunk(chunk).ConfigureAwait(false); return; }
            Content.Append(d.Content);
            Reasoning.Append(d.ReasoningContent);
            if (d.ToolCalls is { } tcs) Calls.Add(tcs);
            if (IsTools) return;
            _held.Add(chunk);
            if (++_chunks > AiDefaults.MaxStreamChunks)
            {
                agent._logger?.Warn($"StreamToolCallChecker: MaxStreamChunks ({AiDefaults.MaxStreamChunks}) exceeded");
                await GoLiveAsync().ConfigureAwait(false);
                return;
            }
            if (hasCalls) { IsTools = true; _held.Clear(); return; }
            if (d.Content.Length == 0 || _mode == StreamCheckModes.Drain) return;
            if (_mode != StreamCheckModes.Window) { await GoLiveAsync().ConfigureAwait(false); return; }
            if (_contentSince == 0) _contentSince = Stopwatch.GetTimestamp();
            else if (Stopwatch.GetElapsedTime(_contentSince) >= StreamCheckModes.WindowDuration) await GoLiveAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Runs the calls in parallel; results come back in call order. Unknown names get an error text as their result.</summary>
    private async Task<List<LlmMessage>> RunToolsAsync(Context ctx, List<LlmToolCall> calls)
    {
        var results = await Task.WhenAll(calls.Select(async c =>
        {
            string content;
            if (!_tools.TryGetValue(c.Name, out var t))
                content = c.Name.Length == 0 ? "错误：工具名称为空，请检查工具调用格式是否正确。" : $"错误：未知工具 '{c.Name}'，请使用已注册的工具。";
            else
            {
                try { content = await t.Tool.InvokeAsync(ctx, c.Arguments).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone)
                {
                    throw NodeError(ToolsNode, new RuleGoException($"failed to invoke tool[name:{c.Name} id:{c.Id}]: {e.Message}", e));
                }
            }
            return LlmMessage.ToolResult(c.Id, content);
        })).ConfigureAwait(false);
        return [.. results];
    }

    /// <summary>Empty or "null" tool arguments become "{}" (Go sanitizeToolCallArguments).</summary>
    internal static List<LlmMessage> SanitizeToolCallArguments(List<LlmMessage> msgs)
    {
        var result = new List<LlmMessage>(msgs.Count);
        foreach (var m in msgs)
        {
            if (m.Role != Roles.Assistant || m.ToolCalls is not { Count: > 0 } calls || !calls.Any(c => c.Arguments.Trim() is "" or "null")) { result.Add(m); continue; }
            var c = m.Clone();
            c.ToolCalls = [.. calls.Select(tc => tc.Arguments.Trim() is "" or "null" ? tc with { Arguments = "{}" } : tc)];
            result.Add(c);
        }
        return result;
    }

    /// <summary>
    /// Folds runs of more than two back-to-back rounds that make the same single call (same name, same arguments up to key order):
    /// only the last two rounds are kept and the first kept result is prefixed with a notice (Go dedupRepetitiveToolCalls).
    /// </summary>
    internal static List<LlmMessage> DedupRepetitiveToolCalls(List<LlmMessage> msgs)
    {
        const int keepLast = 2;
        var rounds = new List<(int Asst, List<int> Tools, string Sig)>();
        for (var i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i];
            if (m.Role != Roles.Assistant || m.ToolCalls is not { Count: > 0 } calls) continue;
            var sig = calls.Count == 1 ? calls[0].Name + "\0" + DoomLoopDetector.NormalizeArgsKeyOrder(calls[0].Arguments) : "";
            var tools = new List<int>();
            for (var j = i + 1; j < msgs.Count && msgs[j].Role == Roles.Tool; j++) tools.Add(j);
            rounds.Add((i, tools, sig));
        }
        if (rounds.Count == 0) return msgs;
        var remove = new HashSet<int>();
        var notices = new Dictionary<int, string>();
        for (var i = 0; i < rounds.Count;)
        {
            if (rounds[i].Sig.Length == 0) { i++; continue; }
            var end = i + 1;
            while (end < rounds.Count && rounds[end].Sig == rounds[i].Sig)
            {
                var prev = rounds[end - 1];
                var prevEnd = prev.Tools.Count > 0 ? prev.Tools[^1] : prev.Asst;
                if (prevEnd + 1 != rounds[end].Asst) break;
                end++;
            }
            if (end - i > keepLast)
            {
                for (var k = i; k < end - keepLast; k++)
                {
                    remove.Add(rounds[k].Asst);
                    remove.UnionWith(rounds[k].Tools);
                }
                var keep = rounds[end - keepLast];
                var name = msgs[keep.Asst].ToolCalls![0].Name;
                if (keep.Tools.Count > 0)
                    notices[keep.Tools[0]] = $"⚠️ 已折叠 {end - i - keepLast} 次对工具「{name}」的连续重复调用（同名同参）。请勿再重复相同调用，重新读取相关文件确认当前状态或换用其他方法。\n\n";
            }
            i = end;
        }
        if (remove.Count == 0 && notices.Count == 0) return msgs;
        var result = new List<LlmMessage>(msgs.Count - remove.Count);
        for (var i = 0; i < msgs.Count; i++)
        {
            if (remove.Contains(i)) continue;
            if (notices.TryGetValue(i, out var n))
            {
                var c = msgs[i].Clone();
                c.Content = n + c.Content;
                result.Add(c);
            }
            else result.Add(msgs[i]);
        }
        return result;
    }
}
