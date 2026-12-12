namespace RuleGo.AI.Settings;

public enum ModelCapability { Vision, FunctionCalling, Streaming, Reasoning, Embedding }

/// <summary>
/// What a model can do, by name: an application registry first (exact, case-insensitive), then the built-in table by the
/// longest pattern the name contains, else vision, function calling and streaming.
/// </summary>
public static class ModelCapabilities
{
    private static readonly ConcurrentDictionary<string, ModelCapability[]> Registry = new();
    private const ModelCapability V = ModelCapability.Vision, F = ModelCapability.FunctionCalling, S = ModelCapability.Streaming, R = ModelCapability.Reasoning;

    private static readonly Dictionary<string, ModelCapability[]> Defaults = new()
    {
        ["gpt-4o"] = [V, F, S], ["gpt-4-turbo"] = [V, F, S], ["gpt-4-vision"] = [V, F, S], ["gpt-4"] = [F, S], ["gpt-4-32k"] = [F, S],
        ["gpt-3.5"] = [F, S], ["o1"] = [V, R], ["o3"] = [V, R], ["o4"] = [V, R],
        ["claude-3"] = [V, F, S], ["claude-4"] = [V, F, S],
        ["glm-4v"] = [V, F, S], ["glm-4.6v"] = [V, F, S], ["glm-4-vision"] = [V, F, S], ["glm-4"] = [F, S], ["glm-3"] = [S], ["glm-5"] = [F, S],
        ["chatglm"] = [S],
        ["qwen-vl"] = [V, S], ["qwen2-vl"] = [V, S], ["qwen2.5-vl"] = [V, S], ["qvq"] = [V, R], ["qwen-turbo"] = [V, F, S],
        ["qwen-plus"] = [V, F, S], ["qwen-max"] = [V, F, S], ["qwen3"] = [V, F, S], ["qwen3.5"] = [V, F, S],
        ["gemini"] = [V, F, S], ["gemma-3"] = [V, S],
        ["llama-2"] = [S], ["llama-3"] = [S], ["mistral"] = [F, S], ["deepseek"] = [F, S, R], ["llava"] = [V], ["cogvlm"] = [V],
        ["internvl"] = [V], ["yi-vl"] = [V],
    };

    public static void Register(string model, params ModelCapability[] capabilities) => Registry[model.ToLowerInvariant()] = capabilities;
    public static void RegisterAll(IEnumerable<(string Model, ModelCapability[] Capabilities)> models)
    {
        foreach (var (m, c) in models) Register(m, c);
    }
    public static void Unregister(string model) => Registry.TryRemove(model.ToLowerInvariant(), out _);
    public static void Clear() => Registry.Clear();

    public static IReadOnlyList<ModelCapability> Get(string model)
    {
        if (model.Length == 0) return [];
        var lower = model.ToLowerInvariant();
        if (Registry.TryGetValue(lower, out var caps)) return caps;
        var best = Defaults.Where(d => lower.Contains(d.Key, StringComparison.Ordinal)).OrderByDescending(d => d.Key.Length).Select(d => d.Value).FirstOrDefault();
        return best ?? [V, F, S];
    }

    public static bool Has(string model, ModelCapability capability) => Get(model).Contains(capability);
    public static bool SupportsVision(string model) => Has(model, ModelCapability.Vision);
    public static bool SupportsFunctionCalling(string model) => Has(model, ModelCapability.FunctionCalling);
    public static bool SupportsReasoning(string model) => Has(model, ModelCapability.Reasoning);
}
