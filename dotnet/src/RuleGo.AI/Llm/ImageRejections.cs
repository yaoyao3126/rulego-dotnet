namespace RuleGo.AI.Llm;

/// <summary>
/// Models found to refuse image input (Go: utils/imgsupport). A model is entered when a request with tool images fails and the same
/// request without them succeeds. The entry expires after <see cref="Ttl"/>, so a wrong one corrects itself.
/// </summary>
public sealed class ImageRejections
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    /// <summary>What the process has learned, shared by all agents.</summary>
    public static ImageRejections Default { get; } = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _since = [];
    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    internal int Count { get { lock (_lock) return _since.Count; } }

    private static string Key(string model) => model.Trim().ToLowerInvariant();

    public bool Contains(string model)
    {
        lock (_lock) return _since.TryGetValue(Key(model), out var at) && Now() - at < Ttl;
    }

    public void Add(string model)
    {
        var key = Key(model);
        if (key.Length == 0) return;
        lock (_lock)
        {
            var now = Now();
            foreach (var (k, at) in _since) if (now - at >= Ttl) _since.Remove(k);
            _since[key] = now;
        }
    }
}
