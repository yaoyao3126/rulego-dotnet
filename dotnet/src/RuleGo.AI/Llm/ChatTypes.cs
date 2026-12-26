namespace RuleGo.AI.Llm;

public static class Roles { public const string System = "system", User = "user", Assistant = "assistant", Tool = "tool"; }

/// <summary>One message on the wire. With <see cref="Parts"/> the content is sent as an array of parts, else as a string.</summary>
public sealed class LlmMessage
{
    public string Role { get; set; } = Roles.User;
    public string Content { get; set; } = "";
    public List<LlmPart>? Parts { get; set; }
    public List<LlmToolCall>? ToolCalls { get; set; }
    public string ToolCallId { get; set; } = "";
    /// <summary>The model's thinking, from reasoning_content. Not sent back.</summary>
    public string ReasoningContent { get; set; } = "";
    /// <summary>Side data that is not sent, such as the image references of a user message (Go schema.Message.Extra).</summary>
    public Dictionary<string, object?>? Extra { get; set; }
    /// <summary>A message that only shows images a tool returned; left out for a model that refuses images. Not sent.</summary>
    public bool ToolImages { get; set; }

    public static LlmMessage System(string content) => new() { Role = Roles.System, Content = content };
    public static LlmMessage User(string content) => new() { Role = Roles.User, Content = content };
    public static LlmMessage Assistant(string content, List<LlmToolCall>? calls = null) => new() { Role = Roles.Assistant, Content = content, ToolCalls = calls };
    public static LlmMessage ToolResult(string callId, string content) => new() { Role = Roles.Tool, ToolCallId = callId, Content = content };

    /// <summary>A shallow copy: lists are copied, their items shared.</summary>
    public LlmMessage Clone() => new()
    {
        Role = Role, Content = Content, Parts = Parts is null ? null : [.. Parts], ToolCalls = ToolCalls is null ? null : [.. ToolCalls],
        ToolCallId = ToolCallId, ReasoningContent = ReasoningContent, Extra = Extra is null ? null : new(Extra), ToolImages = ToolImages,
    };

    /// <summary>The text: content, else the text parts joined by spaces.</summary>
    public string Text => Content.Length > 0 || Parts is null ? Content : string.Join(' ', Parts.Where(p => p.Type == LlmPart.TextType).Select(p => p.Text));
}

/// <summary>A content part: text, or an image given by URL (http(s), data: URL or a reference the caller resolves).</summary>
public sealed record LlmPart(string Type, string Text = "", string ImageUrl = "", string Detail = "")
{
    public const string TextType = "text", ImageType = "image_url";
    public static LlmPart OfText(string text) => new(TextType, text);
    public static LlmPart OfImage(string url, string detail = "") => new(ImageType, ImageUrl: url, Detail: detail);
}

public sealed record LlmToolCall(string Id, string Name, string Arguments, string Type = "function");

/// <summary>A tool offered to the model. <see cref="Parameters"/> is a JSON Schema text; empty means an empty object schema.</summary>
public sealed record LlmToolDefinition(string Name, string Description, string Parameters);

public sealed class LlmUsage
{
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int CachedTokens { get; set; }

    public void Add(LlmUsage? u)
    {
        if (u is null) return;
        PromptTokens += u.PromptTokens; CompletionTokens += u.CompletionTokens; TotalTokens += u.TotalTokens; CachedTokens += u.CachedTokens;
    }
}

public sealed class ChatRequest
{
    public string Model { get; set; } = "";
    public List<LlmMessage> Messages { get; set; } = [];
    public List<LlmToolDefinition>? Tools { get; set; }
    public float? Temperature { get; set; }
    public float? TopP { get; set; }
    public float? PresencePenalty { get; set; }
    public float? FrequencyPenalty { get; set; }
    public int? MaxTokens { get; set; }
    /// <summary>Send max_tokens instead of max_completion_tokens (the Go ai/llm and ai/intent nodes use the older field).</summary>
    public bool LegacyMaxTokens { get; set; }
    public List<string>? Stop { get; set; }
    /// <summary>text, json_object or json_schema; empty sends no response_format.</summary>
    public string ResponseFormat { get; set; } = "";
    public string JsonSchema { get; set; } = "";
    /// <summary>Merged into the top level of the body; regular fields win on a clash. Dotted keys are expanded.</summary>
    public Dictionary<string, object?>? ExtraFields { get; set; }
    /// <summary>Ask for usage in the last stream frame (stream_options.include_usage).</summary>
    public bool IncludeStreamUsage { get; set; } = true;

    public ChatRequest With(string model, List<LlmMessage>? messages = null)
    {
        var r = (ChatRequest)MemberwiseClone();
        if (model.Length > 0) r.Model = model;
        if (messages is not null) r.Messages = messages;
        return r;
    }

    public bool HasToolImages => Messages.Exists(m => m.ToolImages);
    public ChatRequest WithoutToolImages() => With("", [.. Messages.Where(m => !m.ToolImages)]);
}

public sealed record ChatChoice(LlmMessage Message, string FinishReason);

public sealed class ChatResponse
{
    public List<ChatChoice> Choices { get; init; } = [];
    public LlmUsage Usage { get; init; } = new();
    public ChatChoice First => Choices[0];
}

/// <summary>One stream frame's increments: content, thinking and tool-call fragments, and the finish reason or usage when present.</summary>
public sealed record StreamDelta(string Content = "", string ReasoningContent = "", IReadOnlyList<ToolCallDelta>? ToolCalls = null);

/// <summary>A tool-call fragment: id and name usually arrive first, arguments in pieces. Index -1 means the server gave none.</summary>
public sealed record ToolCallDelta(int Index, string Id, string Name, string Arguments);

public sealed record StreamResult(string FinishReason, LlmUsage Usage);

public delegate ValueTask StreamHandler(StreamDelta delta);

/// <summary>Merges streamed tool-call fragments by index (in order of appearance when the server sends none).</summary>
public sealed class ToolCallAccumulator
{
    private readonly SortedDictionary<int, (string Id, string Name, StringBuilder Args)> _items = [];
    private int _next;

    public bool HasCalls => _items.Values.Any(v => v.Name.Trim().Length > 0);

    public void Add(IEnumerable<ToolCallDelta> deltas)
    {
        foreach (var d in deltas)
        {
            var idx = d.Index < 0 ? _next : d.Index;
            if (!_items.TryGetValue(idx, out var item)) { item = ("", "", new StringBuilder()); _next = Math.Max(_next, idx + 1); }
            if (d.Id.Length > 0) item.Id = d.Id;
            if (d.Name.Length > 0) item.Name = d.Name;
            item.Args.Append(d.Arguments);
            _items[idx] = item;
        }
    }

    public List<LlmToolCall> Result() => [.. _items.Values.Select(v => new LlmToolCall(v.Id, v.Name, v.Args.ToString()))];
}
