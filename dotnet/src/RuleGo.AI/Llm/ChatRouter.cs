namespace RuleGo.AI.Llm;

/// <summary>A model endpoint: its client and the model name to use there (empty keeps the request's).</summary>
public sealed record ChatEndpoint(OpenAiClient Client, string Model = "", Settings.ModelParams? Params = null);

/// <summary>
/// Sends a request to the primary endpoint and, once its retries are used up, to each failover endpoint in turn.
/// A failed endpoint is skipped for a cooldown that starts at the base (60s by default) and doubles per consecutive
/// failure up to 10 minutes; a success resets it. A stream that has already delivered output is never switched.
/// An endpoint whose model refuses the images a tool returned gets the request once more without them; that is no failure of the endpoint.
/// </summary>
public sealed class ChatRouter(TimeSpan baseCooldown)
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(60), MaxCooldown = TimeSpan.FromMinutes(10);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (int Fails, DateTimeOffset Until)> _breakers = [];
    private readonly TimeSpan _base = baseCooldown > TimeSpan.Zero ? baseCooldown : DefaultCooldown;
    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public ImageRejections Rejections { get; init; } = ImageRejections.Default;
    public ILogger? Logger { get; init; }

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

    /// <summary>
    /// One endpoint's try. When its model refuses the request over tool images, sends it again without them and remembers the model if
    /// that works; if it does not, the first error is the one to report.
    /// </summary>
    private async Task<T> TryAsync<T>(ChatEndpoint ep, ChatRequest request, Func<ChatRequest, Task<T>> send, Func<bool> delivered, CancellationToken ct)
    {
        var req = Apply(request, ep);
        if (!req.HasToolImages) return await send(req).ConfigureAwait(false);
        if (Rejections.Contains(req.Model))
        {
            Logger?.Debug($"[ChatRouter] model {req.Model} rejects images, tool images left out");
            return await send(req.WithoutToolImages()).ConfigureAwait(false);
        }
        LlmException rejected;
        try { return await send(req).ConfigureAwait(false); }
        catch (LlmException e) when (e.RejectsContent) { rejected = e; }
        Logger?.Warn($"[ChatRouter] model {req.Model} rejected tool images: {rejected.Message}, retrying without images");
        T result;
        try { result = await send(req.WithoutToolImages()).ConfigureAwait(false); }
        catch (Exception) when (!delivered() && !ct.IsCancellationRequested) { throw rejected; }
        Rejections.Add(req.Model);
        Logger?.Warn($"[ChatRouter] model {req.Model} rejects images, no tool images for {ImageRejections.Ttl.TotalMinutes} minutes");
        return result;
    }

    public async Task<ChatResponse> CompleteAsync(IReadOnlyList<ChatEndpoint> eps, ChatRequest request, CancellationToken ct = default)
    {
        Task<ChatResponse> Try(ChatEndpoint ep) => TryAsync(ep, request, r => ep.Client.CompleteAsync(r, ct), () => false, ct);
        if (eps.Count == 1) return await Try(eps[0]).ConfigureAwait(false);
        Exception? last = null;
        foreach (var ep in eps)
        {
            if (IsOpen(ep.Client.BaseUrl)) continue;
            try
            {
                var resp = await Try(ep).ConfigureAwait(false);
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
        var delivered = false;
        ValueTask Deliver(StreamDelta d) { delivered = true; return onDelta(d); }
        Task<StreamResult> Try(ChatEndpoint ep) => TryAsync(ep, request, r => ep.Client.StreamAsync(r, Deliver, policy, ct), () => delivered, ct);
        if (eps.Count == 1) return await Try(eps[0]).ConfigureAwait(false);
        Exception? last = null;
        foreach (var ep in eps)
        {
            if (IsOpen(ep.Client.BaseUrl)) continue;
            try
            {
                var result = await Try(ep).ConfigureAwait(false);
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
