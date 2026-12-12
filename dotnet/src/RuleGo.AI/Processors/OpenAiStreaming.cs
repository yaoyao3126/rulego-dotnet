using RuleGo.AI.Settings;
using RuleGo.Endpoints;
namespace RuleGo.AI.Processors;

/// <summary>
/// The out processor openaiStreamingResponse: writes agent and LLM node outputs as OpenAI chat completions. Chunks
/// (metadata chunk=true) become SSE chat.completion.chunk events; the stream end (stream_completed=true) adds the finish chunk, usage
/// and [DONE]; anything else is one chat.completion JSON. Tool-call chunks go only to AG-UI consumers (X-Stream-Protocol: agui).
/// </summary>
public static class OpenAiStreaming
{
    public const string Name = "openaiStreamingResponse";
    public const string HeaderStreamProtocol = "X-Stream-Protocol", ValueAgui = "agui", DefaultModel = "rulego-model", ChatcmplPrefix = "chatcmpl-";
    private const string EventStream = "text/event-stream", ContentType = "Content-Type";

    public static void Register() => RuleGo.Endpoints.Processors.Out.Register(Name, Process);

    public static bool Process(Router router, Exchange exchange)
    {
        lock (exchange.SyncRoot)
        {
            var isSse = exchange.Out.GetHeader(ContentType).Contains(EventStream, StringComparison.Ordinal);
            if (exchange.Out.Error is { } err) WriteError(exchange, isSse, err);
            else if (exchange.Out.GetMsg() is { } msg) WriteMessage(exchange, msg, isSse);
            return true;
        }
    }

    private static void SetBody(Exchange e, string text) => e.Out.SetBody(Encoding.UTF8.GetBytes(text));
    private static string Sse(object data) => "data: " + GoJson.Serialize(data) + "\n\n";

    private static void WriteError(Exchange e, bool isSse, Exception err)
    {
        var body = new Dict { ["error"] = new Dict { ["message"] = err.Message, ["type"] = isSse ? "stream_error" : "invalid_request_error", ["param"] = null, ["code"] = null } };
        if (isSse)
        {
            SetBody(e, Sse(body));
            e.Out.Flush();
            return;
        }
        e.Out.SetStatusCode(400);
        e.Out.SetHeader(ContentType, "application/json");
        SetBody(e, GoJson.Serialize(body));
    }

    private static void WriteMessage(Exchange e, RuleMsg msg, bool isSse)
    {
        var md = msg.Metadata;
        if (md.GetValue(AiKeys.Stream) == AiKeys.ValueTrue && md.GetValue(AiKeys.FullContent) == AiKeys.ValueTrue) return;
        var id = md.GetValue("id") is { Length: > 0 } i ? i : ChatcmplPrefix + UnixNanos();
        var model = md.GetValue(AiKeys.Model) is { Length: > 0 } m ? m : DefaultModel;
        if (md.GetValue(AiKeys.Chunk) == AiKeys.ValueTrue) WriteChunk(e, msg, id, model, isSse);
        else if (md.GetValue(AiKeys.StreamCompleted) == AiKeys.ValueTrue) WriteCompletion(e, msg, id, model, isSse);
        else WriteFull(e, msg, id, model);
        e.Out.Flush();
    }

    private static long UnixNanos() => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100;
    private static long UnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static bool IsAguiConsumer(Exchange e) => e.In.GetHeader(HeaderStreamProtocol) == ValueAgui;

    private static Dict Chunk(string id, string model, Dict delta, string? finishReason) => new()
    {
        ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = UnixSeconds(), ["model"] = model,
        ["choices"] = new List<object?> { new Dict { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason } },
    };

    private static void WriteChunk(Exchange e, RuleMsg msg, string id, string model, bool isSse)
    {
        if (!isSse) SetSseHeaders(e);
        var isToolCall = msg.Metadata.GetValue(AiKeys.ToolCall) == AiKeys.ValueTrue;
        if (isToolCall && !IsAguiConsumer(e)) return;
        var delta = new Dict();
        if (msg.Metadata.GetValue(AiKeys.ReasoningContent) is { Length: > 0 } reasoning) delta["reasoning_content"] = reasoning;
        if (isToolCall)
        {
            if (GoJson.TryParse(msg.GetData(), out var v) && v is Dict call) delta["tool_calls"] = new List<object?> { call };
        }
        else if (msg.GetData() is { Length: > 0 } content) delta["content"] = content;
        SetBody(e, Sse(Chunk(id, model, delta, null)));
    }

    private static void WriteCompletion(Exchange e, RuleMsg msg, string id, string model, bool isSse)
    {
        if (!isSse) SetSseHeaders(e);
        var text = new StringBuilder();
        if (msg.GetData() is { Length: > 0 } content) text.Append(Sse(Chunk(id, model, new Dict { ["content"] = content }, null)));
        var end = Chunk(id, model, [], "stop");
        if (Tokens(msg, AiKeys.TotalTokens) > 0) end["usage"] = Usage(msg);
        text.Append(Sse(end)).Append("data: [DONE]\n\n");
        SetBody(e, text.ToString());
    }

    private static void WriteFull(Exchange e, RuleMsg msg, string id, string model)
    {
        e.Out.SetHeader(ContentType, "application/json");
        SetBody(e, GoJson.Serialize(new Dict
        {
            ["id"] = id, ["object"] = "chat.completion", ["created"] = UnixSeconds(), ["model"] = model,
            ["choices"] = new List<object?>
            {
                new Dict { ["index"] = 0, ["message"] = new Dict { ["role"] = "assistant", ["content"] = msg.GetData() }, ["finish_reason"] = "stop" },
            },
            ["usage"] = Usage(msg),
        }));
    }

    private static void SetSseHeaders(Exchange e)
    {
        e.Out.SetHeader(ContentType, EventStream);
        e.Out.SetHeader("Cache-Control", "no-cache, no-transform");
        e.Out.SetHeader("Connection", "keep-alive");
        e.Out.SetHeader("X-Accel-Buffering", "no");
    }

    private static int Tokens(RuleMsg msg, string key) =>
        int.TryParse(msg.Metadata.GetValue(key).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static Dict Usage(RuleMsg msg)
    {
        var usage = new Dict
        {
            ["prompt_tokens"] = Tokens(msg, AiKeys.PromptTokens),
            ["completion_tokens"] = Tokens(msg, AiKeys.CompletionTokens),
            ["total_tokens"] = Tokens(msg, AiKeys.TotalTokens),
        };
        if (Tokens(msg, AiKeys.CachedTokens) is > 0 and var cached) usage["prompt_tokens_details"] = new Dict { ["cached_tokens"] = cached };
        return usage;
    }
}
