using System.Net;
using System.Net.Http.Headers;
namespace RuleGo.AI.Llm;

/// <summary>How a stream may be retried after it has started (Go streamRetryMode).</summary>
/// <param name="ProbeChunks">Deltas held back before the first is released; a failure before release is retried. 0 releases at once.</param>
/// <param name="Full">Hold the whole stream back and replay it on success, so a break anywhere is retried (gives up real time).</param>
public sealed record StreamRetryPolicy(int ProbeChunks = 0, bool Full = false)
{
    public static StreamRetryPolicy Immediate { get; } = new();
    public static StreamRetryPolicy For(string mode, int probeChunks = 3) =>
        string.Equals(mode, Settings.StreamRetryModes.Full, StringComparison.OrdinalIgnoreCase) ? new(0, true) : new(probeChunks);
}

/// <summary>
/// Client of an OpenAI-compatible service: chat completions (whole or streamed), image generation.
/// Transport errors, timeouts, 429 and 5xx are retried <see cref="MaxRetries"/> times with backoff 500ms, 1s, 2s, 2s...
/// </summary>
public sealed class OpenAiClient
{
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private const int RetryResponseLimit = 8192;
    /// <summary>Longest wait for response headers; deep-thinking models can take minutes before the first byte.</summary>
    public static TimeSpan ResponseHeaderTimeout { get; set; } = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BaseBackoff = TimeSpan.FromMilliseconds(500), BackoffCap = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http;
    public string BaseUrl { get; }
    public string ApiKey { get; }
    /// <summary>Retries after the first attempt; 0 disables them.</summary>
    public int MaxRetries { get; set => field = Math.Max(0, value); } = Settings.AiDefaults.MaxRetries;

    public OpenAiClient(string baseUrl, string apiKey, HttpClient? http = null)
    {
        BaseUrl = baseUrl.Trim().TrimEnd('/');
        ApiKey = apiKey.Trim();
        _http = http ?? SharedHttp;
    }

    public static TimeSpan BackoffFor(int n) => TimeSpan.FromTicks(Math.Min(BaseBackoff.Ticks << Math.Min(n - 1, 16), BackoffCap.Ticks));

    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        var body = ChatJson.Request(request, stream: false);
        return await RetryAsync(async () =>
        {
            using var resp = await SendAsync("/chat/completions", body, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) throw StatusError((int)resp.StatusCode, text);
            var parsed = ChatJson.Response(text);
            return parsed.Choices.Count > 0 ? parsed : throw new LlmException("模型响应无 choices", 0);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Streams a completion, calling <paramref name="onDelta"/> per frame; returns the finish reason and usage.</summary>
    public async Task<StreamResult> StreamAsync(ChatRequest request, StreamHandler onDelta, StreamRetryPolicy? policy = null, CancellationToken ct = default)
    {
        policy ??= StreamRetryPolicy.Immediate;
        var body = ChatJson.Request(request, stream: true);
        for (var attempt = 0; ; attempt++)
        {
            var gate = new ReleaseGate(onDelta, policy);
            try
            {
                var result = await StreamOnceAsync(body, gate.OnDelta, ct).ConfigureAwait(false);
                await gate.FlushAsync().ConfigureAwait(false);
                return result;
            }
            catch (Exception e) when (attempt < MaxRetries && !ct.IsCancellationRequested && !gate.Released && LlmException.IsRetryable(e))
            {
                await Task.Delay(BackoffFor(attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Holds deltas back until the policy releases them, so a failed attempt can be retried without duplicating output.</summary>
    private sealed class ReleaseGate(StreamHandler target, StreamRetryPolicy policy)
    {
        private readonly List<StreamDelta> _held = [];
        public bool Released { get; private set; }

        public async ValueTask OnDelta(StreamDelta d)
        {
            if (Released) { await target(d).ConfigureAwait(false); return; }
            _held.Add(d);
            if (!policy.Full && _held.Count >= Math.Max(policy.ProbeChunks, 1)) await FlushAsync().ConfigureAwait(false);
        }

        public async ValueTask FlushAsync()
        {
            Released = true;
            foreach (var d in _held) await target(d).ConfigureAwait(false);
            _held.Clear();
        }
    }

    private async Task<StreamResult> StreamOnceAsync(string body, StreamHandler onDelta, CancellationToken ct)
    {
        using var resp = await SendAsync("/chat/completions", body, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.OK) throw StatusError((int)resp.StatusCode, await ReadLimitedAsync(resp, ct).ConfigureAwait(false));
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), Encoding.UTF8);
        var finish = "";
        var usage = new LlmUsage();
        try
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line[5..].TrimStart();
                if (payload == "[DONE]") break;
                if (ChatJson.Frame(payload) is not { } frame) continue;
                if (frame.Usage is { } u) usage = u;
                if (frame.FinishReason.Length > 0) finish = frame.FinishReason;
                if (frame.ToolCalls is { Count: > 0 }) await onDelta(new StreamDelta(ToolCalls: frame.ToolCalls)).ConfigureAwait(false);
                if (frame.Content.Length > 0 || frame.Reasoning.Length > 0) await onDelta(new StreamDelta(frame.Content, frame.Reasoning)).ConfigureAwait(false);
            }
        }
        catch (IOException e) { throw new LlmException($"模型流读取中断: {e.Message}", 0, e); }
        return new(finish, usage);
    }

    public async Task<List<(string Url, string B64Json)>> CreateImageAsync(ImageRequest request, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["model"] = request.Model, ["prompt"] = request.Prompt, ["n"] = request.N,
            ["response_format"] = request.ResponseFormat, ["quality"] = request.Quality, ["size"] = request.Size, ["style"] = request.Style,
        };
        foreach (var k in body.Where(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0).Select(p => p.Key).ToList()) body.Remove(k);
        return await RetryAsync(async () =>
        {
            using var resp = await SendAsync("/images/generations", body.ToJsonString(), ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) throw StatusError((int)resp.StatusCode, text);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? [.. data.EnumerateArray().Select(d => (Str(d, "url"), Str(d, "b64_json")))]
                : new List<(string, string)>();
        }, ct).ConfigureAwait(false);
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private async Task<T> RetryAsync<T>(Func<Task<T>> once, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await once().ConfigureAwait(false); }
            catch (Exception e) when (attempt < MaxRetries && !ct.IsCancellationRequested && LlmException.IsRetryable(e))
            {
                await Task.Delay(BackoffFor(attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (ApiKey.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerTimeout.CancelAfter(ResponseHeaderTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new LlmException($"无法连接模型服务: response header timeout after {ResponseHeaderTimeout}", 0, e);
        }
        catch (HttpRequestException e)
        {
            throw new LlmException($"无法连接模型服务: {e.Message}", 0, e);
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, RetryResponseLimit));
    }

    /// <summary>A non-200 response as an error carrying the service's own message when it sent one.</summary>
    public static LlmException StatusError(int status, string body)
    {
        var message = ChatJson.ErrorMessage(body);
        return new LlmException(message.Length > 0 ? $"模型服务返回 {status}: {message}" : $"模型服务返回 {status}: {Truncate(body.Trim(), 300)}", status);
    }

    internal static string Truncate(string s, int runes)
    {
        var e = StringInfo.GetTextElementEnumerator(s);
        var sb = new StringBuilder();
        for (var n = 0; e.MoveNext(); n++)
        {
            if (n == runes) return sb.Append('…').ToString();
            sb.Append(e.GetTextElement());
        }
        return sb.ToString();
    }
}

public sealed class ImageRequest
{
    public string Model { get; set; } = "";
    public string Prompt { get; set; } = "";
    public int N { get; set; } = 1;
    public string ResponseFormat { get; set; } = "url";
    public string Quality { get; set; } = "";
    public string Size { get; set; } = "";
    public string Style { get; set; } = "";
}
