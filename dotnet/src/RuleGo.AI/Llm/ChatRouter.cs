namespace RuleGo.AI.Llm;

/// <summary>A model endpoint: its client and the model name to use there (empty keeps the request's).</summary>
public sealed record ChatEndpoint(OpenAiClient Client, string Model = "", Settings.ModelParams? Params = null);

/// <summary>
/// Sends a request to the primary endpoint and, once its retries are used up, to each failover endpoint in turn.
/// A failed endpoint is skipped for a cooldown that starts at the base (60s by default) and doubles per consecutive
/// failure up to 10 minutes; a success resets it. A stream that has already delivered output is never switched.
/// </summary>
public sealed class ChatRouter(TimeSpan baseCooldown)
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(60), MaxCooldown = TimeSpan.FromMinutes(10);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (int Fails, DateTimeOffset Until)> _breakers = [];
    private readonly TimeSpan _base = baseCooldown > TimeSpan.Zero ? baseCooldown : DefaultCooldown;
    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    public static TimeSpan Cooldown(int seconds) => seconds <= 0 ? DefaultCooldown : TimeSpan.FromSeconds(seconds);

    public bool IsOpen(string url)
    {
        lock (_lock) return _breakers.TryGetValue(url, out var b) && Now() < b.Until;
    }

    public void Failure(string url)
    {
        lock (_lock)
        {
            var fails = _breakers.GetValueOrDefault(url).Fails + 1;
            var cooldown = _base;
            for (var i = 1; i < fails && cooldown < MaxCooldown; i++) cooldown *= 2;
            if (cooldown > MaxCooldown) cooldown = MaxCooldown;
            _breakers[url] = (fails, Now() + cooldown);
        }
    }

    public void Success(string url)
    {
        lock (_lock) _breakers[url] = (0, default);
    }

    private LlmException AllOpen()
    {
        lock (_lock)
        {
            var now = Now();
            var soonest = _breakers.Values.Where(b => now < b.Until).Select(b => (DateTimeOffset?)b.Until).Min();
            return soonest is { } s
                ? new LlmException($"全部模型端点均处于熔断冷却,约 {Math.Round((s - now).TotalSeconds)}s 后恢复重试")
                : new LlmException("无可用模型端点");
        }
    }

    private static ChatRequest Apply(ChatRequest r, ChatEndpoint ep)
    {
        var req = r.With(ep.Model);
        if (ep.Params is { } p)
        {
            req.Temperature = p.Temperature; req.TopP = p.TopP; req.PresencePenalty = p.PresencePenalty; req.FrequencyPenalty = p.FrequencyPenalty;
            req.MaxTokens = p.MaxTokens > 0 ? p.MaxTokens : null; req.Stop = p.Stop;
            if (p.ExtraFields is not null) req.ExtraFields = p.ExtraFields;
        }
        return req;
    }

    public async Task<ChatResponse> CompleteAsync(IReadOnlyList<ChatEndpoint> eps, ChatRequest request, CancellationToken ct = default)
    {
        if (eps.Count == 1) return await eps[0].Client.CompleteAsync(Apply(request, eps[0]), ct).ConfigureAwait(false);
        Exception? last = null;
        foreach (var ep in eps)
        {
            if (IsOpen(ep.Client.BaseUrl)) continue;
            try
            {
                var resp = await ep.Client.CompleteAsync(Apply(request, ep), ct).ConfigureAwait(false);
                Success(ep.Client.BaseUrl);
                return resp;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = e;
                Failure(ep.Client.BaseUrl);
            }
        }
        throw last is null ? AllOpen() : new LlmException($"主端点与全部备用端点均失败,最后错误: {last.Message}", (last as LlmException)?.Status ?? 0, last);
    }

    public async Task<StreamResult> StreamAsync(IReadOnlyList<ChatEndpoint> eps, ChatRequest request, StreamHandler onDelta, StreamRetryPolicy? policy = null, CancellationToken ct = default)
    {
        if (eps.Count == 1) return await eps[0].Client.StreamAsync(Apply(request, eps[0]), onDelta, policy, ct).ConfigureAwait(false);
        Exception? last = null;
        foreach (var ep in eps)
        {
            if (IsOpen(ep.Client.BaseUrl)) continue;
            var delivered = false;
            try
            {
                var result = await ep.Client.StreamAsync(Apply(request, ep), d => { delivered = true; return onDelta(d); }, policy, ct).ConfigureAwait(false);
                Success(ep.Client.BaseUrl);
                return result;
            }
            catch (Exception e) when (!delivered && (e is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                last = e;
                Failure(ep.Client.BaseUrl);
            }
        }
        throw last is null ? AllOpen() : new LlmException($"主端点与全部备用端点均失败,最后错误: {last.Message}", (last as LlmException)?.Status ?? 0, last);
    }
}
