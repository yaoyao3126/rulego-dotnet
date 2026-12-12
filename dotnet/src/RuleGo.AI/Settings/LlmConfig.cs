namespace RuleGo.AI.Settings;

/// <summary>Connection and generation settings shared by the LLM nodes (Go config.LLMConfig).</summary>
public class LlmConfig
{
    [Field("API URL", "OpenAI-compatible base URL, e.g. https://api.openai.com/v1. Supports ${global.xxx}", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "API key for authentication. Supports ${global.xxx}")] public string Key { get; set; } = "";
    [Field("Model", "Model name, e.g. gpt-4o", Required = true)] public string Model { get; set; } = "";
    [Field("System Prompt", "System prompt. Supports ${} variables and ${include(\"/path/to/file\")}")] public string SystemPrompt { get; set; } = "";
    [Field("Messages", "Preset messages, each with role and content")] public List<ChatMessage>? Messages { get; set; }
    [Field("Images", "Image URLs, data URLs or local files sent with the last user message")] public List<string>? Images { get; set; }
    [Field("Tools", "Tools the agent may call: a name, or {type,name,targetId,config}")] public List<ToolConfig>? Tools { get; set; }
    [Field("Parameters", "Generation parameters")] public ModelParams Params { get; set; } = new();
    [Field("Max Retries", "Retries on the same endpoint for 429, 5xx, network errors and broken stream starts. 0 means 3")] public int MaxRetries { get; set; }
    [Field("Stream Retry Mode", "off (default): retry only before the first chunks are released; full: buffer the whole stream so a mid-stream break can be retried")] public string StreamRetryMode { get; set; } = "";
    [Field("Failover", "Backup endpoints tried in order once the primary's retries are used up")] public List<FailoverEndpoint>? Failover { get; set; }
    [Field("Circuit Cooldown (s)", "Base cooldown after an endpoint fails, doubling per failure up to 10 minutes. 0 means 60")] public int CircuitCooldownSec { get; set; }
}

public sealed class FailoverEndpoint
{
    public string Url { get; set; } = "";
    public string Key { get; set; } = "";
    /// <summary>Empty keeps the primary's model.</summary>
    public string Model { get; set; } = "";
    /// <summary>Null inherits the primary's parameters.</summary>
    [OmitEmpty] public ModelParams? Params { get; set; }
}

/// <summary>Generation parameters (Go config.ModelParams). Zero means unset.</summary>
public sealed class ModelParams
{
    [Field("Temperature", "Sampling temperature in [0.0, 2.0]")] public float Temperature { get; set; }
    [Field("Top P", "Nucleus sampling threshold in [0.0, 1.0]")] public float TopP { get; set; }
    [Field("Presence Penalty", "Penalty for tokens already present")] public float PresencePenalty { get; set; }
    [Field("Frequency Penalty", "Penalty by token frequency")] public float FrequencyPenalty { get; set; }
    [Field("Max Tokens", "Maximum output tokens")] public int MaxTokens { get; set; }
    [Field("Stop", "Stop sequences")] public List<string>? Stop { get; set; }
    [Field("Response Format", "text, json_object or json_schema. Default text")] public string ResponseFormat { get; set; } = "";
    [Field("JSON Schema", "Schema for json_schema output")] public string JsonSchema { get; set; } = "";
    [Field("Keep Think", "Keep <think> blocks in text output")] public bool KeepThink { get; set; }
    [Field("Extra Fields", "Provider-specific request fields; dotted keys such as thinking.type become nested objects")] public Dict? ExtraFields { get; set; }

    public ModelParams Clone() => (ModelParams)MemberwiseClone();
}

/// <summary>A chat message in OpenAI form: content is a string or an array of parts.</summary>
public sealed class ChatMessage
{
    public string Role { get; set; } = "";
    public object? Content { get; set; }
    [JsonName("tool_calls"), OmitEmpty] public List<ChatToolCall>? ToolCalls { get; set; }
    [JsonName("tool_call_id"), OmitEmpty] public string ToolCallId { get; set; } = "";

    /// <summary>The string content, or the first non-empty text part.</summary>
    public string ContentAsString() => Content switch
    {
        string s => s,
        IEnumerable<object?> parts => parts.OfType<IReadOnlyDictionary<string, object?>>()
            .Where(p => p.GetValueOrDefault("type") as string == "text")
            .Select(p => p.GetValueOrDefault("text") as string ?? "").FirstOrDefault(t => t.Length > 0) ?? "",
        _ => "",
    };

    /// <summary>The content as parts: a non-empty string becomes one text part.</summary>
    public List<ContentPart> ContentParts() => Content switch
    {
        string { Length: > 0 } s => [ContentPart.TextPart(s)],
        IEnumerable<object?> parts => [.. parts.OfType<IReadOnlyDictionary<string, object?>>().Select(ContentPart.FromMap)],
        _ => [],
    };

    public bool IsMultimodal => AllImages().Count > 0;

    /// <summary>Every image_url part's URL.</summary>
    public List<string> AllImages() => [.. ContentParts().Where(p => p.Type == "image_url" && p.ImageUrl is { Url.Length: > 0 }).Select(p => p.ImageUrl!.Url)];
}

public sealed class ChatToolCall
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public ChatFunctionCall Function { get; set; } = new();
}

public sealed class ChatFunctionCall
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed class ContentPart
{
    public string Type { get; set; } = "";
    public string Text { get; set; } = "";
    [JsonName("image_url")] public ImageUrl? ImageUrl { get; set; }

    public static ContentPart TextPart(string text) => new() { Type = "text", Text = text };
    public static ContentPart ImagePart(string url, string detail = "") => new() { Type = "image_url", ImageUrl = new() { Url = url, Detail = detail } };

    internal static ContentPart FromMap(IReadOnlyDictionary<string, object?> m)
    {
        var p = new ContentPart { Type = m.GetValueOrDefault("type") as string ?? "", Text = m.GetValueOrDefault("text") as string ?? "" };
        if (m.GetValueOrDefault("image_url") is IReadOnlyDictionary<string, object?> img)
            p.ImageUrl = new() { Url = img.GetValueOrDefault("url") as string ?? "", Detail = img.GetValueOrDefault("detail") as string ?? "" };
        return p;
    }
}

public sealed class ImageUrl
{
    public string Url { get; set; } = "";
    public string Detail { get; set; } = "";
}

/// <summary>An OpenAI-style multi-turn request as accepted in message bodies (Go config.MultiTurnChatRequest).</summary>
public sealed class MultiTurnChatRequest
{
    public string Model { get; set; } = "";
    public List<ChatMessage>? Messages { get; set; }
    public bool Stream { get; set; }
    public ModelParams? Params { get; set; }
    public List<ToolConfig>? Tools { get; set; }
}

/// <summary>One tool of an agent (Go config.Tool). In DSL a bare string is shorthand for {"name": string}.</summary>
public sealed class ToolConfig
{
    /// <summary>rulechain, builtin, agent, mcp, or empty for a name looked up in the factory, the rule config and the registry.</summary>
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Target chain id for rulechain and agent tools.</summary>
    public string TargetId { get; set; } = "";
    /// <summary>JSON Schema of the arguments.</summary>
    public string Parameters { get; set; } = "";
    public Dict? Config { get; set; }
    /// <summary>Milliseconds; 0 means 120000.</summary>
    public long Timeout { get; set; }
}

public static class ToolTypes
{
    public const string RuleChain = "rulechain", Builtin = "builtin", Agent = "agent", Mcp = "mcp";
}

public static class StreamRetryModes { public const string Off = "off", Full = "full"; }

public static class ResponseFormats { public const string Text = "text", JsonObject = "json_object", JsonSchema = "json_schema"; }

/// <summary>Metadata keys and values the AI nodes read and write (Go config constants).</summary>
public static class AiKeys
{
    public const string Stream = "stream", Model = "model", PromptTokens = "prompt_tokens", CompletionTokens = "completion_tokens",
        TotalTokens = "total_tokens", CachedTokens = "cached_tokens", ToolCalls = "tool_calls", FinishReason = "finish_reason",
        Chunk = "chunk", StreamCompleted = "stream_completed", StreamStart = "stream_start", ReasoningContent = "reasoning_content",
        ToolCall = "tool_call", FullContent = "full_content", RuleConfig = "rule_config", ShareRuleContext = "share_rule_context";
    public const string MsgTypeToolCall = "TOOL_CALL", TypeFunction = "function", FinishReasonToolCalls = "tool_calls";
    public const string ValueTrue = "true", ValueFalse = "false", DefaultRole = "user";
}

public static class AiDefaults
{
    public const int MaxStep = 50, MaxToolOutputLength = 50000, ToolTimeoutSec = 120, MaxRetries = 3, MaxStreamChunks = 10000;
    public const float Temperature = 0.7f, TopP = 0.9f, FrequencyPenalty = 0.5f, PresencePenalty = 0.5f;
}

/// <summary>Provider base URLs and default timeouts (Go constants).</summary>
public static class AiConstants
{
    public const string ProviderOpenAI = "https://api.openai.com/v1", ProviderGiteeAI = "https://ai.gitee.com/v1",
        ProviderZhipuAI = "https://open.bigmodel.cn/api/paas/v4", ProviderOllama = "http://localhost:11434/v1",
        ProviderDeepSeek = "https://api.deepseek.com/v1", ProviderMoonshot = "https://api.moonshot.cn/v1",
        ProviderQwen = "https://dashscope.aliyuncs.com/compatible-mode/v1";
    public const string EmbeddingOpenAI = "https://api.openai.com/v1/embeddings", EmbeddingGiteeAI = "https://ai.gitee.com/v1/embeddings";
    public const string DefaultMcpServerAddr = "http://localhost:8080/mcp";
    public static readonly TimeSpan DefaultHttpTimeout = TimeSpan.FromSeconds(30), DefaultMcpTimeout = TimeSpan.FromSeconds(30),
        DefaultLlmTimeout = TimeSpan.FromSeconds(60);
}

public static class ToolsShorthand
{
    /// <summary>Turns string entries of configuration["tools"] into {"name": string} so the list decodes as <see cref="ToolConfig"/>.</summary>
    public static void Normalize(IDictionary<string, object?>? configuration)
    {
        if (configuration?.TryGetValue("tools", out var raw) != true || raw is not IList<object?> list) return;
        for (var i = 0; i < list.Count; i++)
            if (list[i] is string { Length: > 0 } name) list[i] = new Dict { ["name"] = name };
    }
}
