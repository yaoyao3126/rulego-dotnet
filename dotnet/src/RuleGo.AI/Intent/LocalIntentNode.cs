using RuleGo.AI.Embedding;
using RuleGo.AI.Utils;
using RuleGo.Components;
namespace RuleGo.AI.Intent;

public sealed class LocalIntentConfiguration
{
    [Field("API URL", "Embedding API endpoint, e.g. http://localhost:8080/v1/embeddings for TEI or https://ai.gitee.com/v1/embeddings for cloud", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "API key for embedding service. Empty for private deployments without auth")] public string Key { get; set; } = "";
    [Field("Model", "Model name, e.g. BAAI/bge-small-zh-v1.5 or Qwen3-Embedding-8B", Required = true)] public string Model { get; set; } = "";
    [Field("Input Expression", "User input expression. Supports ${msg.key} and ${metadata.key}. Empty uses msg.GetData()")] public string Input { get; set; } = "";
    [Field("Intents", "Inline intent list. Use this or intentsFile")] public List<LocalIntent>? Intents { get; set; }
    [Field("Intents File", "External YAML/JSON file path. Format: {\"intents\":[{\"name\":\"...\",\"description\":\"...\",\"examples\":[\"...\"]}]")] public string IntentsFile { get; set; } = "";
    [Field("Threshold", "Minimum cosine similarity score [0,1] to accept a match. Below this returns defaultIntent")] public double Threshold { get; set; }
    [Field("Min Gap", "Minimum score gap between best and second-best intent. Below this treats as ambiguous match and returns defaultIntent")] public double MinGap { get; set; }
    [Field("Default Intent", "Fallback intent when score is below threshold or match is ambiguous")] public string DefaultIntent { get; set; } = "";
}

public sealed class LocalIntent
{
    [Field("Intent Name", "Unique intent name used as route relation type", Required = true)] public string Name { get; set; } = "";
    [Field("Description", "Intent description, also participates in embedding matching", Required = true)] public string Description { get; set; } = "";
    [Field("Examples", "Example sentences for embedding matching, 3-10 recommended", Required = true)] public List<string>? Examples { get; set; }
}

/// <summary>
/// ai/localIntent: classifies by cosine similarity between the input's embedding and the embeddings of each intent's
/// description and examples, computed once at Init. Below the threshold, or within minGap of the runner-up, it routes Default.
/// </summary>
public sealed class LocalIntentNode : NodeBase, IDesc
{
    private EmbeddingClient _client = null!;
    private Template? _input;
    private List<VectorEntry> _vectors = [];

    public LocalIntentConfiguration Config { get; } = new()
    {
        Threshold = 0.65, MinGap = 0.05, DefaultIntent = RelationTypes.Default,
        Intents =
        [
            new() { Name = "createRule", Description = "创建条件触发的自动化联动规则", Examples = ["有人就开灯", "温度大于30度开空调", "水浸时开风机", "下雨天自动关窗", "离开家的时候关掉所有电器", "每天早上7点开窗帘", "空气质量差就开净化器", "燃气泄漏立刻关阀门"] },
            new() { Name = "control", Description = "控制设备开关或调节参数", Examples = ["打开灯光", "把风机关闭", "关闭客厅灯", "空调调到26度", "让窗帘拉下来", "把门锁上", "电视声音大一点", "关掉所有灯", "启动扫地机器人"] },
            new() { Name = "query", Description = "查询设备当前状态或数值", Examples = ["当前温度多少", "灯是不是开着的", "风机状态怎么样", "空调现在几度", "窗帘拉开着吗", "门锁了没", "现在湿度多少", "热水器还在加热吗"] },
        ],
    };
    public override string Type => "ai/localIntent";
    public override INode New() => new LocalIntentNode();
    public string Desc => "Classify user intent via embedding cosine similarity and route to matching connection. Fast low-cost alternative to LLM-based intent recognition. Pre-computes intent vectors at init, matches at runtime. Routes to matched intent name or default";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Url = Config.Url.Trim();
        if (Config.Url.Length == 0) throw new RuleGoException("url is required");
        Config.Model = Config.Model.Trim();
        if (Config.Model.Length == 0) throw new RuleGoException("model is required");
        var intents = LoadIntents();
        if (intents.Count == 0) throw new RuleGoException("at least one intent must be defined (via intents or intentsFile)");
        Config.Input = Config.Input.Trim();
        if (Config.Input.Length > 0) _input = Template.Create(Config.Input);
        _client = new EmbeddingClient(Config.Url, Config.Key, Config.Model);
        try { _vectors = PrecomputeAsync(intents).GetAwaiter().GetResult(); }
        catch (RuleGoException e) { throw new RuleGoException($"failed to precompute intent vectors: {e.Message}", e); }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        string input;
        try { input = _input is null ? msg.GetData() : Str.ToString(_input.Execute(_input.HasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null)); }
        catch (RuleGoException e) { await ctx.TellFailure(msg, new RuleGoException($"failed to execute input template: {e.Message}", e)); return; }
        input = input.Trim();
        if (input.Length == 0) { await ctx.TellFailure(msg, new RuleGoException("empty user input")); return; }
        List<double[]> vectors;
        try { vectors = await _client.EmbedAsync([input], ctx.Context.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is RuleGoException or HttpRequestException or OperationCanceledException)
        {
            await ctx.TellFailure(msg, new RuleGoException($"failed to compute embedding: {e.Message}", e));
            return;
        }
        if (vectors.Count == 0) { await ctx.TellFailure(msg, new RuleGoException("empty embedding response")); return; }
        var scores = TopScores(vectors[0]);
        if (scores.Count == 0) { await ctx.TellFailure(msg, new RuleGoException("no intent vectors available")); return; }
        var (matched, best) = scores[0];
        var gap = scores.Count >= 2 ? best - scores[1].Score : best;
        var relation = matched;
        if (best < Config.Threshold || (Config.MinGap > 0 && gap < Config.MinGap)) (matched, relation) = (Config.DefaultIntent, RelationTypes.Default);
        msg.Metadata.PutValue(IntentNode.IntentMetadataKey, matched);
        await ctx.TellNext(msg, relation);
    }

    /// <summary>Each intent's best score over its description and examples, highest first.</summary>
    internal List<(string Name, double Score)> TopScores(double[] target)
    {
        var best = new Dictionary<string, double>();
        foreach (var e in _vectors)
            if (Similarity.Cosine(target, e.Vector) is var s && s > best.GetValueOrDefault(e.Name)) best[e.Name] = s;
        return [.. best.Select(kv => (kv.Key, kv.Value)).OrderByDescending(x => x.Value)];
    }

    private List<LocalIntent> LoadIntents()
    {
        if (Config.Intents is { Count: > 0 } inline) return inline;
        Config.IntentsFile = Config.IntentsFile.Trim();
        if (Config.IntentsFile.Length == 0) return [];
        string text;
        try { text = File.ReadAllText(Config.IntentsFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"failed to read intents file '{Config.IntentsFile}': {e.Message}", e); }
        var ext = Path.GetExtension(Config.IntentsFile).ToLowerInvariant();
        object? parsed;
        if (ext is ".yaml" or ".yml")
        {
            try { parsed = MiniYaml.Parse(text); }
            catch (RuleGoException e) { throw new RuleGoException($"failed to parse YAML intents file: {e.Message}", e); }
        }
        else if (!GoJson.TryParse(text, out parsed)) throw new RuleGoException("failed to parse JSON intents file: invalid JSON format: expected {\"intents\":[...]} or [...]");
        var list = parsed switch
        {
            IReadOnlyDictionary<string, object?> m when m.GetValueOrDefault("intents") is List<object?> l => l,
            List<object?> l => l,
            _ => [],
        };
        var intents = list.OfType<IReadOnlyDictionary<string, object?>>().Select(m => { var i = new LocalIntent(); Maps.Decode(m, i); return i; }).ToList();
        return intents.Count > 0 ? intents : throw new RuleGoException($"no intents found in file '{Config.IntentsFile}'");
    }

    private async Task<List<VectorEntry>> PrecomputeAsync(List<LocalIntent> intents)
    {
        var texts = new List<(string Name, string Text)>();
        foreach (var i in intents)
        {
            if (i.Description.Trim() is { Length: > 0 } d) texts.Add((i.Name, d));
            texts.AddRange((i.Examples ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Select(e => (i.Name, e)));
        }
        if (texts.Count == 0) throw new RuleGoException("no text to embed: all intents have empty descriptions and examples");
        const int batch = 10;
        var all = new List<double[]>();
        for (var i = 0; i < texts.Count; i += batch)
        {
            var end = Math.Min(i + batch, texts.Count);
            try { all.AddRange(await _client.EmbedAsync([.. texts[i..end].Select(t => t.Text)]).ConfigureAwait(false)); }
            catch (Exception e) when (e is RuleGoException or HttpRequestException) { throw new RuleGoException($"embedding batch {i}-{end} failed: {e.Message}", e); }
        }
        if (all.Count != texts.Count) throw new RuleGoException($"embedding count mismatch: got {all.Count}, expected {texts.Count}");
        return [.. all.Select((v, i) => new VectorEntry(texts[i].Name, v))];
    }
}
