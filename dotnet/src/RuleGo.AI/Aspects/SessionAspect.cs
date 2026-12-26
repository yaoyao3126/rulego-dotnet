using System.Text.RegularExpressions;
using RuleGo.AI.Llm;
using RuleGo.AI.Session;
using RuleGo.AI.Tools.Common;
using RuleGo.AI.Utils;
using SessionToolCall = RuleGo.AI.Session.ToolCallInfo;
namespace RuleGo.AI.Aspects;

/// <summary>
/// Gives an agent conversation memory (Go: builtin.SessionAspect, order 50). Before a run it finds or creates the session, passes the
/// session's model and extra fields on through metadata, loads history when metadata loadHistory is "true", and saves the user message;
/// after a successful run it saves the tool calls, their results and the answer.
/// </summary>
public sealed partial class SessionAspect(ISessionManager? manager, string defaultScope = "", ILogger? logger = null, int order = 50)
    : IAgentBeforeAspect, IAgentAfterAspect
{
    private const int ImageTokenEstimate = 85, MaxImageHistoryDepth = 4;

    [GeneratedRegex(@"\[图片：[^\]]*\]\n?")]
    private static partial Regex ImagePathMarker();

    public int Order => order;
    public IAgentAspect New() => new SessionAspect(manager, defaultScope, logger, order);
    public bool PointCut(Context ctx, AgentPoint point) => manager is not null;
    private void Log(string m) => logger?.Debug(m);
    private ISessionManager Mgr => manager!;
    private string Scope => defaultScope.Length > 0 ? defaultScope : SessionScopes.PerPeer;

    /// <summary>Two thirds of a token per CJK ideograph, a quarter per other character; at least 1 for non-empty text.</summary>
    internal static int EstimateTokens(string text)
    {
        if (text.Length == 0) return 0;
        int chars = 0, cjk = 0;
        foreach (var r in text.EnumerateRunes()) { chars++; if (r.Value is >= 0x4E00 and <= 0x9FFF) cjk++; }
        return Math.Max(1, cjk * 2 / 3 + (chars - cjk) / 4);
    }

    public Task<AgentInput> BeforeAsync(Context ctx, AgentPoint point, AgentInput input)
    {
        var req = new SessionRequest(point.AgentId, AgentMeta.ChannelOf(point, input), Scope, AgentMeta.ScopeIdOf(point, input), point.UserId);
        Log($"[SessionAspect] Before: agentId={req.AgentId}, channel={req.Channel}, scope={req.Scope}, scopeId={req.ScopeId}, userId={req.UserId}");
        AgentSession sess;
        try { sess = Mgr.GetOrCreate(req); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"[SessionAspect] Before: GetOrCreate failed: {e.Message}");
            return Task.FromResult(input);
        }
        Log($"[SessionAspect] Before: session created/retrieved, key={sess.Key}");
        input.SessionKey = sess.Key;
        if (sess.Metadata.Model.Length > 0)
        {
            input.Metadata[AgentMeta.SessionModel] = sess.Metadata.Model;
            Log($"[SessionAspect] Before: injected session_model={sess.Metadata.Model} into metadata");
        }
        if (sess.Metadata.ExtraFields is { Count: > 0 } extra)
        {
            input.Metadata[AgentMeta.SessionExtraFields] = GoJson.Serialize(extra);
            Log("[SessionAspect] Before: injected session_extra_fields into metadata");
        }
        if (input.Metadata.GetValueOrDefault(AgentMeta.LoadHistory) != "true")
        {
            Log($"[SessionAspect] Before: {AgentMeta.LoadHistory} not set, skipping history load");
            Log($"[SessionAspect] Before: session stats: messages={sess.Metadata.MessageCount}, totalTokens={sess.Metadata.TotalTokenCount}");
            SaveUserMessage(input, sess.Key);
            return Task.FromResult(input);
        }
        if (sess.Metadata.MessageCount >= 10 && sess.Metadata.TotalTokenCount >= 100000)
        {
            Log($"[SessionAspect] Before: auto-triggering compaction for session={sess.Key} (tokens={sess.Metadata.TotalTokenCount}, messages={sess.Metadata.MessageCount})");
            try
            {
                if (Mgr.CompactIfNeeded(sess.Key))
                {
                    Log($"[SessionAspect] Before: compaction completed for session={sess.Key}");
                    sess = Mgr.Get(sess.Key) ?? sess;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] Before: compaction failed: {e.Message}"); }
        }
        var cfg = Mgr.Config;
        var limit = cfg.MaxMessages > 0 ? cfg.MaxMessages : 100;
        var keepToolCalls = cfg.PruningConfig is { KeepToolCallsCount: > 0 } p ? p.KeepToolCallsCount : 5;
        List<SessionMessage> history;
        try { history = Mgr.GetHistory(sess.Key, limit); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            SaveUserMessage(input, sess.Key);
            return Task.FromResult(input);
        }
        history = FilterRecentToolCalls(history, keepToolCalls);
        input.HistoryMessages = ToLlmMessages(history);
        var (converted, total) = InlineRecentHistoryImages(input.HistoryMessages);
        if (total > 0) Log($"[SessionAspect] Before: converted {converted}/{total} history images from local file to base64");
        Log($"[SessionAspect] Before: loaded {history.Count} history messages, session stats: messages={sess.Metadata.MessageCount}, totalTokens={sess.Metadata.TotalTokenCount}");
        SaveUserMessage(input, sess.Key);
        return Task.FromResult(input);
    }

    public Task<AgentOutput> AfterAsync(Context ctx, AgentPoint point, AgentOutput output)
    {
        var key = output.SessionKey.Length > 0 ? output.SessionKey : SessionContext.SessionKeyOf(ctx) ?? "";
        if (key.Length == 0)
        {
            Log("[SessionAspect] After: no sessionKey found, skipping save");
            return Task.FromResult(output);
        }
        Log($"[SessionAspect] After: saving messages for session={key}");
        if (output.Metadata.GetValueOrDefault("_isCommandResponse") is true)
        {
            Log("[SessionAspect] After: command response detected, skipping history save");
            if (Mgr.Get(key) is null)
            {
                Log($"[SessionAspect] After: session not found, recreating session={key}");
                try { Mgr.GetOrCreate(RequestFromKey(key, point)); }
                catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] After: failed to recreate session: {e.Message}"); }
            }
            return Task.FromResult(output);
        }
        var totalTokens = EstimateUserTokens(output.OriginalMessages);
        var (_, tcTokens) = SaveToolCalls(key, output.ToolCalls);
        totalTokens += tcTokens;
        if (output.Content.Length > 0)
        {
            var tokens = EstimateTokens(output.Content);
            try
            {
                Mgr.AddMessage(key, SessionMessage.Create(Roles.Assistant, output.Content, tokens));
                totalTokens += tokens;
                Log($"[SessionAspect] After: assistant message saved, content length={Utf8Text.ByteLen(output.Content)}, tokenCount={tokens}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] After: AddMessage for assistant failed: {e.Message}"); }
        }
        UpdateStats(key, output, totalTokens);
        return Task.FromResult(output);
    }

    private (int Count, int Tokens) SaveToolCalls(string key, List<ToolCallResult> calls)
    {
        var save = Mgr.Config.PruningConfig?.SaveToolCalls ?? true;
        var valid = calls.Where(tc =>
        {
            if (SessionDefaults.IsExecutableToolCallArgs(tc.Name, tc.Arguments)) return true;
            Log($"[SessionAspect] After: skipping invalid tool call, name=\"{tc.Name}\", callId=\"{tc.CallId}\"");
            return false;
        }).ToList();
        if (valid.Count == 0 || !save)
        {
            if (calls.Count > 0) Log(save ? "[SessionAspect] After: all tool calls skipped because they are invalid" : "[SessionAspect] After: skipping tool calls save (SaveToolCalls=false)");
            return (0, 0);
        }
        int count = 0, tokens = 0, callTokens = 0;
        var infos = new List<SessionToolCall>();
        foreach (var tc in valid)
        {
            var args = SessionDefaults.ProcessToolCallArguments(tc.Arguments);
            infos.Add(new(tc.CallId, tc.Name, args));
            callTokens += EstimateTokens(tc.Name) + EstimateTokens(args);
        }
        try
        {
            var m = SessionMessage.Create(Roles.Assistant, "", callTokens);
            m.ToolCalls = infos;
            Mgr.AddMessage(key, m);
            count++; tokens += callTokens;
            Log($"[SessionAspect] After: assistant tool call message saved, toolCalls={infos.Count}, tokenCount={callTokens}");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] After: AddMessage for assistant tool call failed: {e.Message}"); }
        foreach (var tc in valid)
        {
            var result = SessionDefaults.ProcessToolResult(tc.Error is { } err ? $"Error: {err.Message}" : tc.Result);
            var t = EstimateTokens(result);
            try
            {
                var m = SessionMessage.Create(Roles.Tool, result, t);
                m.ToolCallId = tc.CallId;
                Mgr.AddMessage(key, m);
                count++; tokens += t;
                Log($"[SessionAspect] After: tool result message saved, tool={tc.Name}, callId={tc.CallId}, tokenCount={t}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] After: AddMessage for tool result failed: {e.Message}"); }
        }
        return (count, tokens);
    }

    private static int EstimateUserTokens(List<LlmMessage> messages)
    {
        if (messages.LastOrDefault(m => m.Role == Roles.User) is not { } m) return 0;
        var tokens = EstimateTokens(m.Content);
        var images = ImagesOfExtra(m.Extra);
        return tokens + (images.Count > 0 ? images.Count : m.Parts?.Count(p => p.Type == LlmPart.ImageType) ?? 0) * ImageTokenEstimate;
    }

    private void UpdateStats(string key, AgentOutput output, int estimated)
    {
        var sess = Mgr.Get(key);
        if (sess is null)
        {
            Log("[SessionAspect] After: Get session for stats update failed: session not found");
            return;
        }
        if (output.TokenUsage.TotalTokens > 0 && output.Content.Length > 0) sess.Metadata.TotalTokenCount = output.TokenUsage.TotalTokens;
        try
        {
            Mgr.Update(sess);
            Log($"[SessionAspect] After: session stats updated, messages={sess.Metadata.MessageCount}, tokens={sess.Metadata.TotalTokenCount} (model={output.TokenUsage.TotalTokens}, estimated={estimated})");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] After: Update session failed: {e.Message}"); }
    }

    private SessionRequest RequestFromKey(string key, AgentPoint point)
    {
        try
        {
            var (agentId, channel, scope, scopeId) = SessionKeys.Parse(key);
            return new(agentId, channel, scope, scopeId, point.UserId);
        }
        catch (RuleGoException e)
        {
            Log($"[SessionAspect] parseSessionKeyToRequest: failed to parse sessionKey: {e.Message}, using point info");
            return new(point.AgentId, AgentMeta.ChannelOf(point), Scope, point.ThreadId, point.UserId);
        }
    }

    /// <summary>Keeps only the last <paramref name="keep"/> tool-call groups (assistant call message and its tool results); drops empty assistant messages.</summary>
    internal static List<SessionMessage> FilterRecentToolCalls(List<SessionMessage> msgs, int keep)
    {
        if (keep <= 0 || msgs.Count == 0) return msgs;
        static bool IsCall(SessionMessage m) => m.Role == Roles.Assistant && m.ToolCalls is { Count: > 0 };
        var starts = msgs.Select((m, i) => (m, i)).Where(x => IsCall(x.m)).Select(x => x.i).ToList();
        if (starts.Count <= keep) return msgs;
        var kept = starts.Skip(starts.Count - keep).ToHashSet();
        var result = new List<SessionMessage>();
        var group = -1;
        for (var i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i];
            if (IsCall(m)) { group = i; if (kept.Contains(i)) result.Add(m); continue; }
            if (m.Role == Roles.Assistant && m.Content.Length == 0) continue;
            if (m.Role == Roles.Tool) { if (group >= 0 && kept.Contains(group)) result.Add(m); continue; }
            group = -1;
            result.Add(m);
        }
        return result;
    }

    /// <summary>Drops tool-call groups whose calls do not all have a result, and stray tool messages, so the history is valid to send.</summary>
    internal static List<SessionMessage> SanitizeToolCallHistory(List<SessionMessage> msgs)
    {
        var result = new List<SessionMessage>();
        for (var i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i];
            if (m.Role == Roles.Tool) continue;
            if (m.Role != Roles.Assistant || m.ToolCalls is not { Count: > 0 }) { result.Add(m); continue; }
            var end = i + 1;
            while (end < msgs.Count && msgs[end].Role == Roles.Tool) end++;
            var expected = m.ToolCalls.Where(tc => tc.Id.Trim().Length > 0).Select(tc => tc.Id).ToHashSet();
            var matched = new List<SessionMessage>();
            var seen = new HashSet<string>();
            for (var j = i + 1; j < end; j++)
                if (expected.Contains(msgs[j].ToolCallId) && seen.Add(msgs[j].ToolCallId)) matched.Add(msgs[j]);
            if (expected.Count > 0 && seen.Count == expected.Count) { result.Add(m); result.AddRange(matched); }
            i = end - 1;
        }
        return result;
    }

    internal static List<LlmMessage> ToLlmMessages(List<SessionMessage> msgs)
    {
        var result = new List<LlmMessage>();
        foreach (var m in SanitizeToolCallHistory(msgs))
        {
            switch (m.Role)
            {
                case Roles.Assistant:
                    if (m.Content.Length == 0 && m.ToolCalls is not { Count: > 0 }) continue;
                    result.Add(LlmMessage.Assistant(m.Content, m.ToolCalls is { Count: > 0 } tcs
                        ? [.. tcs.Select(tc => new LlmToolCall(tc.Id, tc.Name, ObjectArgsOrEmpty(tc.Arguments)))] : null));
                    break;
                case Roles.Tool:
                    result.Add(LlmMessage.ToolResult(m.ToolCallId, ImageSink.WithoutMarkers(m.Content)));
                    break;
                default:
                    if (m.Images is { Count: > 0 } imgs)
                    {
                        List<LlmPart> parts = [.. imgs.Select(u => LlmPart.OfImage(u, "auto"))];
                        if (m.Content.Length > 0) parts.Add(LlmPart.OfText(m.Content));
                        result.Add(new LlmMessage { Role = m.Role, Parts = parts });
                    }
                    else result.Add(new LlmMessage { Role = m.Role, Content = m.Content });
                    break;
            }
        }
        return result;
    }

    /// <summary>Arguments that parse as a JSON object, else "{}".</summary>
    internal static string ObjectArgsOrEmpty(string args) =>
        args is "" or "null" || !GoJson.TryParse(args, out var v) || v is not Dict ? "{}" : args;

    internal static List<string> ImagesOfExtra(Dictionary<string, object?>? extra) =>
        extra?.GetValueOrDefault("images") is string s && GoJson.TryParse(s, out var v) && v is List<object?> l ? [.. l.OfType<string>()] : [];

    private void SaveUserMessage(AgentInput input, string key)
    {
        if (input.Messages.LastOrDefault(m => m.Role == Roles.User) is not { } msg) return;
        var content = msg.Content;
        if (content.Length == 0 && msg.Parts is { } parts) content = parts.FirstOrDefault(p => p.Type == LlmPart.TextType && p.Text.Length > 0)?.Text ?? "";
        var images = ImagesOfExtra(msg.Extra);
        if (images.Count == 0 && msg.Parts is { } ps) images = [.. ps.Where(p => p.Type == LlmPart.ImageType && p.ImageUrl.Length > 0).Select(p => p.ImageUrl)];
        if (images.Count > 0) content = ImagePathMarker().Replace(content, "").Trim();
        var saved = images.Where(i => Images.IsLocalFilePath(i) || Images.IsBase64Image(i) || Images.IsExternalUrl(i)).ToList();
        var tokens = EstimateTokens(content) + saved.Count * ImageTokenEstimate;
        var m = SessionMessage.Create(Roles.User, content, tokens);
        m.Images = saved.Count > 0 ? saved : null;
        try
        {
            Mgr.AddMessage(key, m);
            Log($"[SessionAspect] Before: pre-saved user message (images={saved.Count}, tokens={tokens})");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"[SessionAspect] Before: pre-save user message failed: {e.Message}"); }
    }

    /// <summary>
    /// Inlines local image files of the latest multimodal message among the last four as data URLs; older messages with local images
    /// become text with "[图片]" placeholders.
    /// </summary>
    internal static (int Converted, int Total) InlineRecentHistoryImages(List<LlmMessage> history)
    {
        int converted = 0, total = 0;
        for (var i = history.Count - 1; i >= Math.Max(0, history.Count - MaxImageHistoryDepth); i--)
        {
            if (history[i].Parts is not { Count: > 0 } parts) continue;
            for (var j = 0; j < parts.Count; j++)
            {
                var p = parts[j];
                if (p.Type != LlmPart.ImageType || !Images.IsLocalFilePath(p.ImageUrl)) continue;
                total++;
                try
                {
                    var data = Images.LoadLocalImage(p.ImageUrl);
                    if (Images.ParseBase64Image(data).MimeType.Length == 0) continue;
                    parts[j] = p with { ImageUrl = data };
                    converted++;
                }
                catch (RuleGoException) { }
            }
            break;
        }
        foreach (var m in history)
        {
            if (m.Parts is not { Count: > 0 } parts || !parts.Any(p => p.Type == LlmPart.ImageType && Images.IsLocalFilePath(p.ImageUrl))) continue;
            m.Content = string.Join('\n', parts.Where(p => p.Type == LlmPart.ImageType || p.Text.Length > 0).Select(p => p.Type == LlmPart.ImageType ? "[图片]" : p.Text));
            m.Parts = null;
        }
        return (converted, total);
    }
}
