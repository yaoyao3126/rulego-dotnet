using Microsoft.AspNetCore.Http;
namespace RuleGo.AI.Tests;

public sealed class JevTests
{
    static JevTests() => AiComponents.Register();

    /// <summary>A System One server that answers every question with the given answer objects, keyed by question id.</summary>
    private static Task<FakeServer> SystemOne(Func<JsonObject, JsonObject> answers, int status = 200) => FakeServer.StartAsync(async (http, body) =>
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        var req = (JsonObject)JsonNode.Parse(body)!;
        await http.Response.WriteAsync(new JsonObject { ["model"] = "jev-x", ["answers"] = answers(req), ["usage"] = new JsonObject { ["input_tokens"] = 7, ["output_tokens"] = 1 } }.ToJsonString());
    });

    private static List<object?> Options(params string[] names) => [.. names.Select(n => (object?)new Dict { ["name"] = n, ["description"] = n + " desc" })];

    [Fact]
    public async Task Jev_Choice_RoutesByOption_AndTagsExtras()
    {
        await using var s1 = await SystemOne(_ => new JsonObject
        {
            ["answer"] = new JsonObject { ["type"] = "choice", ["choice"] = "refund", ["confidence"] = 0.9, ["probabilities"] = new JsonObject { ["refund"] = 0.9, ["other"] = 0.1 } },
            ["urgent"] = new JsonObject { ["type"] = "noul", ["noul"] = 0.8, ["confidence"] = 0.6 },
        });
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/jev", new Dict
        {
            ["url"] = s1.Url, ["key"] = "k", ["question"] = "which intent", ["answerType"] = "choice", ["options"] = Options("refund", "other"),
            ["extraQuestions"] = new List<object?> { new Dict { ["id"] = "urgent", ["type"] = "noul", ["question"] = "is it urgent" } },
        }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("{\"text\":\"money back\"}", DataTypes.Json));
            Assert.Null(err);
            Assert.Equal("refund", rel);
            Assert.Equal("refund", msg.Metadata.GetValue("jev.answer"));
            Assert.Equal("0.9", msg.Metadata.GetValue("jev.answer.confidence"));
            Assert.Equal("0.8", msg.Metadata.GetValue("jev.urgent"));
            Assert.Equal("jev-x", msg.Metadata.GetValue("jev.model"));
            Assert.Equal("7/1", msg.Metadata.GetValue("jev.usage"));
            var sent = JsonNode.Parse(s1.Requests.First().Body)!;
            Assert.Equal("money back", sent["state"]!["text"]!.GetValue<string>());
            Assert.Equal("refund desc", sent["questions"]!["answer"]!["criteria"]!["refund"]!.GetValue<string>());
            Assert.Equal("Bearer k", s1.Requests.First().Headers["Authorization"]);
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Jev_LowConfidence_GoesDefault_AndScoreWritesPayload()
    {
        await using var s1 = await SystemOne(req => new JsonObject { ["answer"] = req["questions"]!["answer"]!["type"]!.GetValue<string>() == "score"
            ? new JsonObject { ["type"] = "score", ["score"] = 1.6, ["confidence"] = 0.95 }
            : new JsonObject { ["type"] = "choice", ["choice"] = "a", ["confidence"] = 0.2 } });
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/jev", new Dict { ["url"] = s1.Url, ["key"] = "k", ["question"] = "q", ["answerType"] = "choice", ["options"] = Options("a", "b") }));
        try { Assert.Equal(RelationTypes.Default, (await T.Run(e, T.Msg("x"))).Relation); }
        finally { T.Del(id); }
        id = T.Id();
        e = T.New(id, T.Chain(id, "ai/jev", new Dict { ["url"] = s1.Url, ["key"] = "k", ["question"] = "rate", ["answerType"] = "score", ["options"] = Options("low", "mid", "high"), ["outputTo"] = "data" }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("x"));
            Assert.Null(err);
            Assert.Equal("high", rel);
            var j = JsonNode.Parse(msg.GetData())!;
            Assert.Equal(1.6, j["answer"]!.GetValue<double>());
            Assert.Equal("high", j["level"]!.GetValue<string>());
            Assert.Equal(DataTypes.Json, msg.DataType);
        }
        finally { T.Del(id); }
    }

    [Theory]
    [InlineData(0.7, "True")]
    [InlineData(0.3, "False")]
    public async Task JevFilter_RoutesTrueFalse(double noul, string relation)
    {
        await using var s1 = await SystemOne(_ => new JsonObject { ["answer"] = new JsonObject { ["type"] = "noul", ["noul"] = noul, ["confidence"] = 0.9 } });
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/jevFilter", new Dict { ["url"] = s1.Url, ["key"] = "k", ["question"] = "destructive" }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("rm -rf /"));
            Assert.Null(err);
            Assert.Equal(relation, rel);
            Assert.Equal(noul.ToString(System.Globalization.CultureInfo.InvariantCulture), msg.Metadata.GetValue("jevFilter.answer"));
            Assert.Equal("rm -rf /", JsonNode.Parse(s1.Requests.First().Body)!["state"]!.GetValue<string>());
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Jev_ApiError_AndBadConfig()
    {
        await using var s1 = await SystemOne(_ => [], status: 401);
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/jevFilter", new Dict { ["url"] = s1.Url, ["key"] = "k", ["question"] = "q" }));
        try
        {
            var (_, err, rel) = await T.Run(e, T.Msg("x"));
            Assert.Equal(RelationTypes.Failure, rel);
            Assert.Contains("System One API error (HTTP 401)", err!.Message);
        }
        finally { T.Del(id); }
        Assert.Contains("choice requires at least 2 options", Assert.ThrowsAny<Exception>(() => T.New(T.Id(), T.Chain("j", "ai/jev", new Dict { ["key"] = "k", ["question"] = "q", ["answerType"] = "choice", ["options"] = Options("a") }))).Message);
        Assert.Contains("id 'answer' is reserved", Assert.ThrowsAny<Exception>(() => T.New(T.Id(), T.Chain("j", "ai/jev", new Dict { ["key"] = "k", ["question"] = "q", ["answerType"] = "noul", ["extraQuestions"] = new List<object?> { new Dict { ["id"] = "answer", ["question"] = "x" } } }))).Message);
    }
}
