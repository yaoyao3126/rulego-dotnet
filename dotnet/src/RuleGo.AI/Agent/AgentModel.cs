using System.Text.RegularExpressions;
using RuleGo.AI.Llm;
using RuleGo.AI.Settings;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Agent;

/// <summary>Per-run model overrides a session can set (Go dynamic_model.go context values).</summary>
public static class SessionModelContext
{
    private static readonly ContextKey<string> ModelKey = new("sessionModel");
    private static readonly ContextKey<Dict> ExtraKey = new("sessionExtraFields");

    public static Context WithModel(Context ctx, string model) => ModelKey.With(ctx, model);
    public static string Model(Context ctx) => ModelKey.Get(ctx) ?? "";
    public static Context WithExtraFields(Context ctx, Dict fields) => fields.Count == 0 ? ctx : ExtraKey.With(ctx, fields);
    public static Dict? ExtraFields(Context ctx) => ExtraKey.Get(ctx);

    /// <summary>Carries metadata session_model and session_extra_fields (JSON) into the context.</summary>
    public static Context FromMetadata(Context ctx, IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null) return ctx;
        if (metadata.GetValueOrDefault(Aspects.AgentMeta.SessionModel) is { Length: > 0 } m) ctx = WithModel(ctx, m);
        if (metadata.GetValueOrDefault(Aspects.AgentMeta.SessionExtraFields) is { Length: > 0 } raw && GoJson.TryParse(raw, out var v) && v is Dict { Count: > 0 } d)
            ctx = WithExtraFields(ctx, d);
        return ctx;
    }
}

/// <summary>The model's answer to one call: the assistant message and that call's usage.</summary>
public sealed record ModelReply(LlmMessage Message, LlmUsage Usage);

/// <summary>
/// The agent's chat model (Go CreateChatModel with its retry, failover, dynamic-model and tool-image wrappers): an OpenAI-compatible
/// endpoint retried on transient errors, failover endpoints behind a circuit breaker, the session's model and extra fields applied per call,
/// and, for a vision model, images that tools left in the run's <see cref="ImageSink"/> shown to the model after the tool result.
/// </summary>
public sealed partial class AgentChatModel
{
    private readonly LlmConfig _cfg;
    private readonly List<ChatEndpoint> _endpoints;
    private readonly ChatRouter _router;
    private readonly StreamRetryPolicy _policy;
    private static readonly string[] ProxyVars = ["HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy"];

    public bool Vision { get; }
    public string Model => _cfg.Model;

    [GeneratedRegex(@"^\[图片引用:(img-\d+)\]$", RegexOptions.Multiline)]
    private static partial Regex ToolImageMarker();

    private AgentChatModel(LlmConfig cfg, List<ChatEndpoint> endpoints, bool vision)
    {
        _cfg = cfg;
        _endpoints = endpoints;
        _router = new ChatRouter(ChatRouter.Cooldown(cfg.CircuitCooldownSec));
        _policy = StreamRetryPolicy.For(cfg.StreamRetryMode);
        Vision = vision;
    }

    /// <param name="maxRetries">Retries per endpoint; 0 means 3.</param>
    public static AgentChatModel Create(LlmConfig cfg, int maxRetries, bool vision, ILogger? logger = null, HttpClient? http = null)
    {
        if (ProxyVars.Any(v => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))))
            logger?.Warn("[CreateChatModel] 检测到 HTTP_PROXY/HTTPS_PROXY 环境变量，LLM 请求会走代理，可能导致 SSE 流被中断（Error in input stream）。如非必要请清除代理");
        var retries = maxRetries > 0 ? maxRetries : AiDefaults.MaxRetries;
        OpenAiClient Client(string url, string key)
        {
            if (url.Trim().Length == 0) throw new RuleGoException("URL is missing");
            return new OpenAiClient(url, key, http) { MaxRetries = retries };
        }
        var endpoints = new List<ChatEndpoint> { new(Client(cfg.Url, cfg.Key)) };
        foreach (var (ep, i) in (cfg.Failover ?? []).Select((e, i) => (e, i)))
        {
            var model = ep.Model.Length > 0 ? ep.Model : cfg.Model;
            try { endpoints.Add(new(Client(ep.Url.Length > 0 ? ep.Url : cfg.Url, ep.Key.Length > 0 ? ep.Key : cfg.Key), model, ep.Params is null ? null : WithDefaults(ep.Params))); }
            catch (RuleGoException e) { throw new RuleGoException($"failed to create failover model #{i + 1} ({model}): {e.Message}", e); }
        }
        if (endpoints.Count > 1 && !string.Equals(cfg.StreamRetryMode, StreamRetryModes.Full, StringComparison.OrdinalIgnoreCase))
            logger?.Warn("[FailoverChatModel] streamRetryMode=off: failover covers only connect/early-stream errors; mid-stream breaks pass through. Set streamRetryMode=full for mid-stream failover.");
        return new AgentChatModel(cfg, endpoints, vision);
    }

    /// <summary>Sampling parameters left at 0 take the defaults 0.7 / 0.9 / 0.5 / 0.5.</summary>
    private static ModelParams WithDefaults(ModelParams p)
    {
        var c = p.Clone();
        if (c.Temperature == 0) c.Temperature = AiDefaults.Temperature;
        if (c.TopP == 0) c.TopP = AiDefaults.TopP;
        if (c.FrequencyPenalty == 0) c.FrequencyPenalty = AiDefaults.FrequencyPenalty;
        if (c.PresencePenalty == 0) c.PresencePenalty = AiDefaults.PresencePenalty;
        return c;
    }

    internal ChatRequest BuildRequest(Context ctx, List<LlmMessage> messages, List<LlmToolDefinition>? tools)
    {
        var p = WithDefaults(_cfg.Params);
        var sessionModel = SessionModelContext.Model(ctx);
        var extra = SessionModelContext.ExtraFields(ctx);
        return new ChatRequest
        {
            Model = sessionModel.Length > 0 ? sessionModel : _cfg.Model,
            Messages = TransformToolImages(ctx, messages),
            Tools = tools is { Count: > 0 } ? tools : null,
            Temperature = p.Temperature, TopP = p.TopP, FrequencyPenalty = p.FrequencyPenalty, PresencePenalty = p.PresencePenalty,
            MaxTokens = p.MaxTokens > 0 ? p.MaxTokens : null,
            Stop = p.Stop is { Count: > 0 } ? p.Stop : null,
            ExtraFields = extra is { Count: > 0 } ? ExtraFields.Merge(p.ExtraFields, extra) : p.ExtraFields,
        };
    }

    public async Task<ModelReply> GenerateAsync(Context ctx, List<LlmMessage> messages, List<LlmToolDefinition>? tools)
    {
        var resp = await _router.CompleteAsync(_endpoints, BuildRequest(ctx, messages, tools), ctx.Token).ConfigureAwait(false);
        return new(resp.First.Message, resp.Usage);
    }

    public Task<StreamResult> StreamAsync(Context ctx, List<LlmMessage> messages, List<LlmToolDefinition>? tools, StreamHandler onDelta) =>
        _router.StreamAsync(_endpoints, BuildRequest(ctx, messages, tools), onDelta, _policy, ctx.Token);

    /// <summary>
    /// Removes "[图片引用:img-N]" marker lines; for a vision model with a sink, each tool message with markers is followed by a user
    /// message holding those images (Go ToolImageModel).
    /// </summary>
    internal List<LlmMessage> TransformToolImages(Context ctx, List<LlmMessage> input)
    {
        if (!input.Any(m => m.Content.Contains("[图片引用:", StringComparison.Ordinal))) return input;
        var sink = ImageSink.Of(ctx);
        var restore = Vision && sink is not null;
        var output = new List<LlmMessage>(input.Count + 1);
        foreach (var m in input)
        {
            var refs = ToolImageMarker().Matches(m.Content);
            if (refs.Count == 0) { output.Add(m); continue; }
            var clone = m.Clone();
            clone.Content = ToolImageMarker().Replace(m.Content, "");
            output.Add(clone);
            if (!restore || m.Role != Roles.Tool) continue;
            var parts = new List<LlmPart> { LlmPart.OfText("上一条工具结果附带了图片，请直接查看图片并结合图片内容回答") };
            foreach (Match r in refs)
                foreach (var url in sink!.Resolve(r.Groups[1].Value) ?? []) parts.Add(LlmPart.OfImage(url));
            if (parts.Count > 1) output.Add(new LlmMessage { Role = Roles.User, Parts = parts });
        }
        return output;
    }
}
