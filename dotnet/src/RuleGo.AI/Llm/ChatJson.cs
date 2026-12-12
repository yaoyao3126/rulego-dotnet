namespace RuleGo.AI.Llm;

/// <summary>Chat Completions wire format: request bodies, responses and stream frames.</summary>
internal static class ChatJson
{
    public static string Request(ChatRequest r, bool stream)
    {
        var body = new JsonObject { ["model"] = r.Model, ["messages"] = new JsonArray([.. r.Messages.Select(Message)]) };
        if (r.Tools is { Count: > 0 }) body["tools"] = new JsonArray([.. r.Tools.Select(Tool)]);
        Put(body, "temperature", r.Temperature);
        Put(body, "top_p", r.TopP);
        Put(body, "presence_penalty", r.PresencePenalty);
        Put(body, "frequency_penalty", r.FrequencyPenalty);
        if (r.MaxTokens is > 0) body[r.LegacyMaxTokens ? "max_tokens" : "max_completion_tokens"] = r.MaxTokens;
        if (r.Stop is { Count: > 0 }) body["stop"] = new JsonArray([.. r.Stop.Select(s => (JsonNode)s)]);
        if (ResponseFormat(r) is { } rf) body["response_format"] = rf;
        body["stream"] = stream;
        if (stream && r.IncludeStreamUsage) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (ExtraFields.Expand(r.ExtraFields) is { Count: > 0 } extra)
            foreach (var (k, v) in extra)
                if (!body.ContainsKey(k)) body[k] = ToNode(v);
        return body.ToJsonString();
    }

    private static void Put(JsonObject o, string key, float? v)
    {
        if (v is { } f && f != 0) o[key] = f;
    }

    private static JsonObject? ResponseFormat(ChatRequest r)
    {
        if (r.ResponseFormat.Length == 0) return null;
        var rf = new JsonObject { ["type"] = r.ResponseFormat };
        if (r.JsonSchema.Length > 0)
            rf["json_schema"] = new JsonObject { ["name"] = "response", ["schema"] = JsonNode.Parse(r.JsonSchema), ["strict"] = false };
        return rf;
    }

    private static JsonObject Message(LlmMessage m)
    {
        var o = new JsonObject { ["role"] = m.Role };
        if (m.Parts is { Count: > 0 }) o["content"] = new JsonArray([.. m.Parts.Select(Part)]);
        else if (m.Content.Length > 0 || m.ToolCalls is not { Count: > 0 }) o["content"] = m.Content;
        if (m.ToolCalls is { Count: > 0 })
            o["tool_calls"] = new JsonArray([.. m.ToolCalls.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["type"] = c.Type.Length > 0 ? c.Type : "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
            })]);
        if (m.ToolCallId.Length > 0) o["tool_call_id"] = m.ToolCallId;
        return o;
    }

    private static JsonObject Part(LlmPart p)
    {
        if (p.Type != LlmPart.ImageType) return new JsonObject { ["type"] = "text", ["text"] = p.Text };
        var img = new JsonObject { ["url"] = p.ImageUrl };
        if (p.Detail.Length > 0) img["detail"] = p.Detail;
        return new JsonObject { ["type"] = "image_url", ["image_url"] = img };
    }

    private static JsonObject Tool(LlmToolDefinition t)
    {
        var fn = new JsonObject { ["name"] = t.Name };
        if (t.Description.Length > 0) fn["description"] = t.Description;
        fn["parameters"] = t.Parameters.Trim().Length > 0 ? JsonNode.Parse(t.Parameters) : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        return new JsonObject { ["type"] = "function", ["function"] = fn };
    }

    /// <summary>A configuration value (maps, lists, scalars from GoJson) as a JSON node.</summary>
    public static JsonNode? ToNode(object? v) => v is null ? null : JsonNode.Parse(GoJson.Serialize(v));

    public static ChatResponse Response(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var choices = new List<ChatChoice>();
            if (root.TryGetProperty("choices", out var cs) && cs.ValueKind == JsonValueKind.Array)
                foreach (var c in cs.EnumerateArray())
                    choices.Add(new(c.TryGetProperty("message", out var m) ? ParseMessage(m) : new LlmMessage { Role = Roles.Assistant }, Str(c, "finish_reason")));
            return new() { Choices = choices, Usage = root.TryGetProperty("usage", out var u) ? Usage(u) : new() };
        }
        catch (JsonException e) { throw new LlmException($"模型响应解析失败: {e.Message}", 0, e) { }; }
    }

    private static LlmMessage ParseMessage(JsonElement m)
    {
        var msg = new LlmMessage { Role = Str(m, "role") is { Length: > 0 } r ? r : Roles.Assistant, ReasoningContent = Str(m, "reasoning_content") };
        if (m.TryGetProperty("content", out var c))
        {
            if (c.ValueKind == JsonValueKind.String) msg.Content = c.GetString()!;
            else if (c.ValueKind == JsonValueKind.Array)
                msg.Content = string.Concat(c.EnumerateArray().Where(p => Str(p, "type") == "text").Select(p => Str(p, "text")));
        }
        if (m.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
            msg.ToolCalls = [.. tcs.EnumerateArray().Select(t => new LlmToolCall(Str(t, "id"), Fn(t, "name"), Fn(t, "arguments")))];
        return msg;
    }

    private static string Fn(JsonElement call, string name) => call.TryGetProperty("function", out var f) ? Str(f, name) : "";

    public static LlmUsage Usage(JsonElement u) => u.ValueKind != JsonValueKind.Object ? new() : new()
    {
        PromptTokens = Int(u, "prompt_tokens"), CompletionTokens = Int(u, "completion_tokens"), TotalTokens = Int(u, "total_tokens"),
        CachedTokens = u.TryGetProperty("prompt_tokens_details", out var d) && d.ValueKind == JsonValueKind.Object ? Int(d, "cached_tokens") : 0,
    };

    internal sealed record ParsedFrame(string Content, string Reasoning, List<ToolCallDelta>? ToolCalls, string FinishReason, LlmUsage? Usage);

    /// <summary>One stream frame; null when it is not JSON or carries nothing. An error frame throws.</summary>
    public static ParsedFrame? Frame(string payload)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload); } catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                throw new LlmException($"模型流返回错误: {Str(err, "message")}", 0);
            var usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? Usage(u) : null;
            if (!root.TryGetProperty("choices", out var cs) || cs.ValueKind != JsonValueKind.Array || cs.GetArrayLength() == 0)
                return new("", "", null, "", usage);
            var ch = cs[0];
            if (usage is null && ch.TryGetProperty("usage", out var cu) && cu.ValueKind == JsonValueKind.Object) usage = Usage(cu);
            var delta = ch.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
            List<ToolCallDelta>? calls = null;
            if (delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                calls = [.. tcs.EnumerateArray().Select(t => new ToolCallDelta(t.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : -1, Str(t, "id"), Fn(t, "name"), Fn(t, "arguments")))];
            return delta.ValueKind == JsonValueKind.Object
                ? new(Str(delta, "content"), Str(delta, "reasoning_content"), calls, Str(ch, "finish_reason"), usage)
                : new("", "", null, Str(ch, "finish_reason"), usage);
        }
    }

    /// <summary>error.message of an error body, or "".</summary>
    public static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e)
                ? e.ValueKind == JsonValueKind.Object ? Str(e, "message") : e.ValueKind == JsonValueKind.String ? e.GetString()! : ""
                : "";
        }
        catch (JsonException) { return ""; }
    }

    internal static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}

public static class ExtraFields
{
    /// <summary>
    /// Expands dotted keys into nested objects: {"thinking.type": "enabled"} becomes {"thinking": {"type": "enabled"}}.
    /// Plain keys go in first and dotted keys after, so a dotted override refines a whole nested value deterministically.
    /// </summary>
    public static Dictionary<string, object?>? Expand(IReadOnlyDictionary<string, object?>? fields)
    {
        if (fields is not { Count: > 0 }) return null;
        var output = new Dictionary<string, object?>();
        foreach (var (k, v) in fields.Where(f => !f.Key.Contains('.', StringComparison.Ordinal))) output[k] = Copy(v);
        foreach (var (k, v) in fields.Where(f => f.Key.Contains('.', StringComparison.Ordinal)))
        {
            var parts = k.Split('.');
            var cur = output;
            foreach (var p in parts[..^1])
            {
                if (cur.GetValueOrDefault(p) is not Dictionary<string, object?> next) cur[p] = next = [];
                cur = next;
            }
            cur[parts[^1]] = Copy(v);
        }
        return output;
    }

    /// <summary>Nested maps are copied so expanding into them never edits the node configuration.</summary>
    private static object? Copy(object? v) => v is IReadOnlyDictionary<string, object?> m ? m.ToDictionary(e => e.Key, e => Copy(e.Value)) : v;

    /// <summary>Overrides on top of a base map (session over node configuration).</summary>
    public static Dictionary<string, object?> Merge(IReadOnlyDictionary<string, object?>? baseFields, IReadOnlyDictionary<string, object?>? overrides)
    {
        var merged = new Dictionary<string, object?>();
        foreach (var (k, v) in baseFields ?? new Dictionary<string, object?>()) merged[k] = v;
        foreach (var (k, v) in overrides ?? new Dictionary<string, object?>()) merged[k] = v;
        return merged;
    }
}
