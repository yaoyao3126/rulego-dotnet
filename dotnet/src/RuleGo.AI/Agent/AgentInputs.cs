using RuleGo.AI.Llm;
using RuleGo.AI.Settings;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Agent;

/// <summary>Turns a rule message into the agent's input messages (Go ConvertRuleMsgToAgentInput).</summary>
public static class AgentInputs
{
    /// <summary>
    /// A JSON body with "messages" gives the conversation (images handled per message), else the preset messages rendered against the
    /// message, else the body as one user message. The node's own images are added to the last user message. The system prompt is put
    /// first unless a system message is already there.
    /// </summary>
    public static List<LlmMessage> FromRuleMsg(IRuleContext ctx, RuleMsg msg, Template? systemPrompt, string systemPromptRaw,
        IReadOnlyList<(string Role, Template Content)> presets, IReadOnlyList<Template> presetImages, string model, string agentId, ILogger? logger)
    {
        var data = msg.GetData();
        var env = ctx.GetEnv(msg, true);
        logger?.Debug($"[ConvertRuleMsgToAgentInput] modelName={model}, dataType={msg.DataType}");
        var messages = new List<LlmMessage>();
        if (msg.DataType == DataTypes.Json) ParseChatMessages(data, agentId, messages, logger);
        if (messages.Count == 0)
        {
            if (presets.Count > 0) messages.AddRange(presets.Select(p => new LlmMessage { Role = p.Role, Content = p.Content.ExecuteAsString(env) }));
            else messages.Add(LlmMessage.User(data));
        }
        AddPresetImages(messages, [.. presetImages.Select(t => t.ExecuteAsString(env)).Where(i => i.Length > 0)], logger);
        if (systemPromptRaw.Length > 0 && !messages.Any(m => m.Role == Roles.System))
            messages.Insert(0, LlmMessage.System(systemPrompt is { HasVar: true } t ? t.ExecuteAsString(env) : systemPromptRaw));
        return messages;
    }

    /// <summary>Adds the images after the last user message's text and own images; without a user message they are ignored.</summary>
    private static void AddPresetImages(List<LlmMessage> messages, List<string> images, ILogger? logger)
    {
        if (messages.LastOrDefault(m => m.Role == Roles.User) is not { } last || ImageParts(images, logger) is not { Count: > 0 } parts) return;
        if (last.Parts is not { Count: > 0 }) last.Parts = last.Content.Length > 0 ? [LlmPart.OfText(last.Content)] : [];
        last.Content = "";
        last.Parts.AddRange(parts);
        logger?.Debug($"[ConvertRuleMsgToAgentInput] appended {parts.Count} preset image(s) to last user message");
    }

    private static void ParseChatMessages(string data, string agentId, List<LlmMessage> output, ILogger? logger)
    {
        MultiTurnChatRequest req;
        try { req = GoJson.Deserialize<MultiTurnChatRequest>(data); }
        catch (Exception e) when (e is RuleGoException or JsonException or InvalidCastException or FormatException)
        {
            logger?.Warn($"[ConvertRuleMsgToAgentInput] failed to unmarshal chat request: {e.Message}");
            return;
        }
        foreach (var m in req.Messages ?? []) if (Convert(m, agentId, logger) is { } lm) output.Add(lm);
    }

    /// <summary>
    /// Images always go to the model. One that cannot read them answers with an error, which is easier to trace than an image that was
    /// left out because of the model's name.
    /// </summary>
    internal static LlmMessage? Convert(ChatMessage m, string agentId, ILogger? logger)
    {
        var images = m.AllImages();
        logger?.Debug($"[ConvertRuleMsgToAgentInput] message role={m.Role}, images count={images.Count}");
        var content = m.ContentAsString();
        if (images.Count == 0) return Build(m, content, null, null);
        var (finalContent, extra) = DescribeImages(images, content, agentId, logger);
        var parts = ImageParts(images, logger);
        if (finalContent.Length > 0) parts.Add(LlmPart.OfText(finalContent));
        return Build(m, "", extra, parts);
    }

    private static LlmMessage? Build(ChatMessage m, string content, Dictionary<string, object?>? extra, List<LlmPart>? parts)
    {
        if (m.Role == Roles.Assistant && content.Length == 0 && m.ToolCalls is not { Count: > 0 } && parts is not { Count: > 0 }) return null;
        return new LlmMessage
        {
            Role = m.Role,
            Content = parts is { Count: > 0 } ? "" : content,
            Parts = parts is { Count: > 0 } ? parts : null,
            Extra = extra,
            ToolCalls = m.ToolCalls is { Count: > 0 } tcs ? [.. tcs.Select(tc => new LlmToolCall(tc.Id, tc.Function.Name, NormalizeArguments(tc.Function.Arguments), tc.Type.Length > 0 ? tc.Type : "function"))] : null,
            ToolCallId = m.ToolCallId,
        };
    }

    /// <summary>Trimmed arguments when they are a JSON object, else "{}".</summary>
    internal static string NormalizeArguments(string arguments)
    {
        var a = arguments.Trim();
        return a is "" or "null" || !GoJson.TryParse(a, out var v) || v is not Dict ? "{}" : a;
    }

    /// <summary>
    /// Adds a line per image to the text ("[图片：path]" for saved data URLs and local files, "[图片链接：url]" for links) and records the
    /// references in extra["images"] as a JSON array text.
    /// </summary>
    internal static (string Content, Dictionary<string, object?>? Extra) DescribeImages(List<string> images, string content, string agentId, ILogger? logger)
    {
        var info = new List<string>();
        var refs = new List<object?>();
        foreach (var img in images)
        {
            if (Images.IsBase64Image(img))
            {
                try
                {
                    var path = Images.SaveBase64(img, agentId);
                    info.Add($"[图片：{path}]");
                    refs.Add(path);
                    logger?.Debug($"[ConvertRuleMsgToAgentInput] saved base64 image to temp file: {path}");
                }
                catch (RuleGoException e)
                {
                    info.Add("[图片：Base64格式]");
                    logger?.Warn($"[ConvertRuleMsgToAgentInput] failed to save base64 image to temp file: {e.Message}");
                }
            }
            else if (Images.IsLocalFilePath(img)) { info.Add($"[图片：{img}]"); refs.Add(img); }
            else { info.Add($"[图片链接：{img}]"); refs.Add(img); }
        }
        var text = string.Join('\n', info);
        var final = text.Length == 0 ? content : content.Length > 0 ? content + "\n" + text : text;
        return (final, refs.Count > 0 ? new() { ["images"] = GoJson.Serialize(refs) } : null);
    }

    /// <summary>Data URLs as they are, local files as data URLs, links as links; an image that cannot be read is skipped with a warning.</summary>
    private static List<LlmPart> ImageParts(List<string> images, ILogger? logger)
    {
        var parts = new List<LlmPart>();
        foreach (var img in images)
        {
            if (Images.IsBase64Image(img))
            {
                var (mime, b64) = Images.ParseBase64Image(img);
                if (mime.Length > 0 && b64.Length > 0) parts.Add(LlmPart.OfImage($"data:{mime};base64,{b64}", "auto"));
                else logger?.Warn($"[ConvertRuleMsgToAgentInput] failed to parse base64 image: mimeType={mime}, dataLen={b64.Length}");
            }
            else if (Images.IsLocalFilePath(img))
            {
                string loaded;
                try { loaded = Images.LoadLocalImage(img); }
                catch (RuleGoException e)
                {
                    logger?.Warn($"[ConvertRuleMsgToAgentInput] failed to load local image: {img}, error: {e.Message}");
                    continue;
                }
                var (mime, b64) = Images.ParseBase64Image(loaded);
                if (mime.Length > 0 && b64.Length > 0) parts.Add(LlmPart.OfImage(loaded, "auto"));
            }
            else parts.Add(LlmPart.OfImage(img, "auto"));
        }
        return parts;
    }
}
