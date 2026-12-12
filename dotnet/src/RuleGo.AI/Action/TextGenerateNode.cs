using System.Text.RegularExpressions;
using RuleGo.AI.Settings;
using RuleGo.AI.Llm;
using RuleGo.Components;
namespace RuleGo.AI.Action;

public sealed class TextGenerateConfiguration
{
    [Field("API URL", "LLM API base URL. Supports OpenAI-compatible endpoints", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "API key for authentication", Required = true)] public string Key { get; set; } = "";
    [Field("Model", "Model name, e.g. gpt-4o, o1-mini", Required = true)] public string Model { get; set; } = "";
    [Field("System Prompt", "System prompt to define model behavior and response style. Supports ${} placeholder variables")] public string SystemPrompt { get; set; } = "";
    [Field("Messages", "Chat message list for conversation context. Each item has role and content fields")] public List<TextMessage>? Messages { get; set; }
    [Field("Images", "Image URLs for multimodal input. Supports ${} placeholder variables")] public List<string>? Images { get; set; }
    [Field("Parameters", "LLM generation parameters including temperature, maxTokens, etc.")] public TextParams Params { get; set; } = new();
}

public sealed class TextMessage
{
    [Field("Role", "Message role: user or assistant")] public string Role { get; set; } = "";
    [Field("Content", "Message content. Supports ${} placeholder variables")] public string Content { get; set; } = "";
}

public sealed class TextParams
{
    [Field("Temperature", "Sampling temperature in [0.0, 2.0]. Higher values produce more random and creative output")] public float Temperature { get; set; }
    [Field("Top P", "Nucleus sampling threshold in [0.0, 1.0]. Selects tokens from top p% probability candidates")] public float TopP { get; set; }
    [Field("Presence Penalty", "Penalty for tokens already present in text. Range [0.0, 1.0]")] public float PresencePenalty { get; set; }
    [Field("Frequency Penalty", "Penalty based on token frequency in text. Range [0.0, 1.0]")] public float FrequencyPenalty { get; set; }
    [Field("Max Tokens", "Maximum number of tokens in the output")] public int MaxTokens { get; set; }
    [Field("Stop Sequences", "List of strings that cause the model to stop generating")] public List<string>? Stop { get; set; }
    [Field("Response Format", "Output format: text, json_object, or json_schema. Default is text")] public string ResponseFormat { get; set; } = "";
    [Field("JSON Schema", "JSON Schema for structured output when responseFormat is json_schema")] public string JsonSchema { get; set; } = "";
    [Field("Keep Think", "Keep thinking process in output. Only applies to text response format")] public bool KeepThink { get; set; }
}

/// <summary>ai/llm: one chat completion from configured prompts; the reply becomes the message data.</summary>
public sealed partial class TextGenerateNode : NodeBase, IDesc
{
    private OpenAiClient _client = null!;
    private Template _systemPrompt = null!;
    private List<(string Role, Template Content)> _messages = [];
    private List<Template> _images = [];
    private bool _hasVar;

    public TextGenerateConfiguration Config { get; } = new()
    {
        Url = AiConstants.ProviderGiteeAI, Model = "o1-mini", Params = new() { Temperature = 0.6f, TopP = 0.75f },
    };
    public override string Type => "ai/llm";
    public override INode New() => new TextGenerateNode();
    public string Desc => "Send prompts to an AI LLM model via chat completion API. Supports system/user messages, multimodal image input, and configurable generation parameters. Routes result to Success/Failure chain.";

    [GeneratedRegex(@"<think>[\s\S]*?</think>")]
    internal static partial Regex ThinkBlock();

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Url = Config.Url.Trim();
        if (Config.Url.Length == 0) throw new RuleGoException("URL is missing");
        Config.Key = Config.Key.Trim();
        _client = new OpenAiClient(Config.Url, Config.Key) { MaxRetries = 0 };
        _systemPrompt = Template.Create(Config.SystemPrompt);
        _messages = [.. (Config.Messages ?? []).Select(m => (m.Role.Trim() is { Length: > 0 } r ? r : Roles.User, Template.Create(m.Content)))];
        _images = [.. (Config.Images ?? []).Select(i => Template.Create(i))];
        _hasVar = _systemPrompt.HasVar || _messages.Exists(m => m.Content.HasVar) || _images.Exists(i => i.HasVar);
        var format = Config.Params.ResponseFormat.Trim();
        Config.Params.ResponseFormat = format is ResponseFormats.JsonObject or ResponseFormats.JsonSchema ? format : ResponseFormats.Text;
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var env = _hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
        string content;
        try { content = await CompleteAsync(env, ctx.Context.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is RuleGoException or HttpRequestException or JsonException or OperationCanceledException)
        {
            await ctx.TellFailure(msg, e);
            return;
        }
        msg.DataType = Config.Params.ResponseFormat == ResponseFormats.Text ? DataTypes.Text : DataTypes.Json;
        msg.SetData(content);
        await ctx.TellSuccess(msg);
    }

    private async Task<string> CompleteAsync(Dict? env, CancellationToken ct)
    {
        var messages = new List<LlmMessage>();
        if (_systemPrompt.ExecuteAsString(env) is { Length: > 0 } system) messages.Add(LlmMessage.System(system));
        for (var i = 0; i < _messages.Count; i++)
        {
            var (role, template) = _messages[i];
            var text = template.ExecuteAsString(env);
            if (i == _messages.Count - 1 && _images.Count > 0)
                messages.Add(new LlmMessage { Role = role, Parts = [.. _images.Select(t => LlmPart.OfImage(t.ExecuteAsString(env), "auto")), LlmPart.OfText(text)] });
            else messages.Add(new LlmMessage { Role = role, Content = text });
        }
        var p = Config.Params;
        if (p.JsonSchema.Length > 0) JsonDocument.Parse(p.JsonSchema).Dispose();
        var resp = await _client.CompleteAsync(new ChatRequest
        {
            Model = Config.Model, Messages = messages, Temperature = p.Temperature, TopP = p.TopP, PresencePenalty = p.PresencePenalty,
            FrequencyPenalty = p.FrequencyPenalty, MaxTokens = p.MaxTokens, LegacyMaxTokens = true, Stop = p.Stop,
            ResponseFormat = p.ResponseFormat, JsonSchema = p.JsonSchema,
        }, ct).ConfigureAwait(false);
        return PostProcess(string.Concat(resp.Choices.Select(c => c.Message.Content)), p.ResponseFormat, p.KeepThink);
    }

    /// <summary>Drops &lt;think&gt; blocks unless kept for text; JSON output also loses a ```json fence.</summary>
    internal static string PostProcess(string content, string responseFormat, bool keepThink)
    {
        if (responseFormat == ResponseFormats.Text)
            return keepThink ? content : ThinkBlock().Replace(content, "").TrimStart('\n');
        content = ThinkBlock().Replace(content, "").TrimStart('\n');
        if (content.StartsWith("```json\n", StringComparison.Ordinal)) content = content["```json\n".Length..];
        if (content.EndsWith("\n```", StringComparison.Ordinal)) content = content[..^"\n```".Length];
        return content;
    }
}
