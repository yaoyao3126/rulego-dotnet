using System.Text.RegularExpressions;
using RuleGo.AI.Llm;
using RuleGo.Components;
namespace RuleGo.AI.Intent;

public sealed class IntentConfiguration
{
    [Field("API URL", "LLM API base URL, e.g. https://ai.gitee.com/v1. Supports ${include()} for file references", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "LLM API key for authentication", Required = true)] public string Key { get; set; } = "";
    [Field("Model", "LLM model name, e.g. Qwen2.5-72B-Instruct", Required = true)] public string Model { get; set; } = "";
    [Field("Input Expression", "User input expression. Supports ${msg.key} and ${metadata.key}. Empty uses msg.GetData()")] public string Input { get; set; } = "";
    [Field("Intents", "Predefined intent list for classification", Required = true)] public List<IntentDef>? Intents { get; set; }
    [Field("Default Intent", "Fallback intent when no match found")] public string DefaultIntent { get; set; } = "";
    [Field("System Prompt", "Custom system prompt. Supports ${include()} for file references. Empty uses built-in default")] public string SystemPrompt { get; set; } = "";
    [Field("Temperature", "Model temperature parameter, lower values for more deterministic output")] public float Temperature { get; set; }
    [Field("Max Tokens", "Maximum output tokens. 0 uses model default")] public int MaxTokens { get; set; }
}

public sealed class IntentDef
{
    [Field("Intent Name", "Unique intent name used as route relation type", Required = true)] public string Name { get; set; } = "";
    [Field("Description", "Intent description for prompt generation", Required = true)] public string Description { get; set; } = "";
}

/// <summary>ai/intent: asks an LLM which configured intent the input is, writes it to metadata "intent" and routes by its name.</summary>
public sealed partial class IntentNode : NodeBase, IDesc
{
    public const string IntentMetadataKey = "intent";
    private OpenAiClient _client = null!;
    private Template? _systemPrompt, _input;
    private bool _hasVar;

    public IntentConfiguration Config { get; } = new()
    {
        Url = Settings.AiConstants.ProviderGiteeAI, Model = "Qwen2.5-72B-Instruct", DefaultIntent = RelationTypes.Default, Temperature = 0.1f,
        Intents = [new() { Name = "createRule", Description = "创建联动规则" }, new() { Name = "control", Description = "控制设备" }, new() { Name = "query", Description = "查询设备状态" }],
    };
    public override string Type => "ai/intent";
    public override INode New() => new IntentNode();
    public string Desc => "Classify user intent via LLM and route to matching connection. Sends user input with predefined intent list to LLM, routes to matched intent name or default";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Url = Config.Url.Trim();
        if (Config.Url.Length == 0) throw new RuleGoException("URL is required");
        Config.Key = Config.Key.Trim();
        if (Config.Key.Length == 0) throw new RuleGoException("API Key is required");
        if (Config.Intents is not { Count: > 0 }) throw new RuleGoException("at least one intent must be defined");
        _client = new OpenAiClient(Config.Url, Config.Key) { MaxRetries = 0 };
        if (Config.SystemPrompt.Length > 0) { _systemPrompt = Template.Create(Config.SystemPrompt); _hasVar |= _systemPrompt.HasVar; }
        Config.Input = Config.Input.Trim();
        if (Config.Input.Length > 0) { _input = Template.Create(Config.Input); _hasVar |= _input.HasVar; }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var env = _hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
        string input;
        try { input = _input is null ? msg.GetData() : Str.ToString(_input.Execute(env)); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, new RuleGoException($"failed to execute user input template: {e.Message}", e)); return; }
        input = input.Trim();
        if (input.Length == 0) { await ctx.TellFailure(msg, new RuleGoException("empty user input")); return; }
        string intent;
        try { intent = await RecognizeAsync(input, env, ctx.Context.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is RuleGoException or HttpRequestException or OperationCanceledException)
        {
            await ctx.TellFailure(msg, new RuleGoException($"failed to call AI Model: {e.Message}", e));
            return;
        }
        msg.Metadata.PutValue(IntentMetadataKey, intent);
        await ctx.TellNext(msg, IsValid(intent) ? intent : RelationTypes.Default);
    }

    private async Task<string> RecognizeAsync(string input, Dict? env, CancellationToken ct)
    {
        var prompt = _systemPrompt?.ExecuteAsString(env) ?? DefaultPrompt();
        var resp = await _client.CompleteAsync(new ChatRequest
        {
            Model = Config.Model, Messages = [LlmMessage.System(prompt), LlmMessage.User(input)], Temperature = Config.Temperature,
            MaxTokens = Config.MaxTokens > 0 ? Config.MaxTokens : null, LegacyMaxTokens = true,
        }, ct).ConfigureAwait(false);
        if (resp.Choices.Count == 0) return Config.DefaultIntent;
        var content = CleanResponse(resp.First.Message.Content);
        return IsValid(content) ? content : Config.DefaultIntent;
    }

    [GeneratedRegex(@"(?s)```(?:\w+)?\s*\n?(.*?)\n?```")]
    private static partial Regex CodeBlock();

    /// <summary>The first line of the reply, out of a code fence and without quotes.</summary>
    internal static string CleanResponse(string content)
    {
        content = content.Trim();
        if (CodeBlock().Match(content) is { Success: true } m) content = m.Groups[1].Value;
        content = content.Trim().Trim('"', '\'', '`').Trim();
        if (content.IndexOf('\n', StringComparison.Ordinal) is var idx and >= 0) content = content[..idx];
        return content.Trim();
    }

    internal string DefaultPrompt()
    {
        var intents = Config.Intents ?? [];
        return $"""
            你是一个意图分类器。根据用户输入，判断属于以下哪个意图：
            {string.Join("\n", intents.Select(i => $"- {i.Name}: {i.Description}"))}

            规则：
            - 只输出意图名称，不要输出任何其他内容
            - 意图必须是以下之一：{string.Join("、", intents.Select(i => i.Name))}
            - 无法判断时输出：{Config.DefaultIntent}
            """;
    }

    private bool IsValid(string intent) => Config.Intents?.Exists(i => i.Name == intent) == true;
}
