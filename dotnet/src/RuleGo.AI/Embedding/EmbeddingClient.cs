using System.Net.Http.Headers;
namespace RuleGo.AI.Embedding;

/// <summary>Client of an OpenAI-style embeddings endpoint, given by its full URL (TEI, Gitee AI, OpenAI ...).</summary>
public sealed class EmbeddingClient(string url, string apiKey, string model, HttpClient? http = null)
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _http = http ?? SharedHttp;
    public string Url { get; } = url;
    public string ApiKey { get; } = apiKey;
    public string Model { get; } = model;

    public async Task<List<double[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (texts.Count == 0) return [];
        var body = new JsonObject { ["input"] = new JsonArray([.. texts.Select(t => (JsonNode)t)]), ["model"] = Model };
        using var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (ApiKey.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(request, ct).ConfigureAwait(false); }
        catch (HttpRequestException e) { throw new RuleGoException($"http request failed: {e.Message}", e); }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode != System.Net.HttpStatusCode.OK) throw new RuleGoException($"embedding api error: status={(int)resp.StatusCode}, body={text}");
            return Extract(text);
        }
    }

    internal static List<double[]> Extract(string text)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException e) { throw new RuleGoException($"failed to parse response: {e.Message}", e); }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var data)) throw new RuleGoException("missing 'data' field in response");
            if (data.ValueKind != JsonValueKind.Array) throw new RuleGoException("invalid 'data' field format");
            var result = new List<double[]>();
            var i = 0;
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new RuleGoException($"invalid item format at index {i}");
                if (!item.TryGetProperty("embedding", out var emb)) throw new RuleGoException($"missing 'embedding' field at index {i}");
                if (emb.ValueKind != JsonValueKind.Array) throw new RuleGoException($"invalid embedding format at index {i}");
                result.Add([.. emb.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new RuleGoException($"non-numeric value in embedding at index {i}"))]);
                i++;
            }
            return result;
        }
    }
}

public sealed record VectorEntry(string Name, double[] Vector);

public readonly record struct MatchResult(string Name, double Score, double Gap, string Runner);

public static class Similarity
{
    public static double Cosine(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        if (a.Count != b.Count || a.Count == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Count; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>The most similar entry; the first wins ties.</summary>
    public static (string Name, double Score) BestMatch(double[] target, IReadOnlyList<VectorEntry> entries)
    {
        if (entries.Count == 0) return ("", 0);
        var (name, best) = (entries[0].Name, Cosine(target, entries[0].Vector));
        for (var i = 1; i < entries.Count; i++)
            if (Cosine(target, entries[i].Vector) is var s && s > best) (name, best) = (entries[i].Name, s);
        return (name, best);
    }

    /// <summary>The best entry, the runner-up, and the gap between them (the score itself with one entry).</summary>
    public static MatchResult BestMatchWithGap(double[] target, IReadOnlyList<VectorEntry> entries)
    {
        if (entries.Count == 0) return default;
        if (entries.Count == 1) { var s = Cosine(target, entries[0].Vector); return new(entries[0].Name, s, s, ""); }
        var scored = entries.Select((e, i) => (e.Name, Score: Cosine(target, e.Vector), i)).OrderByDescending(x => x.Score).ThenBy(x => x.i).ToList();
        return new(scored[0].Name, scored[0].Score, scored[0].Score - scored[1].Score, scored[1].Name);
    }
}
