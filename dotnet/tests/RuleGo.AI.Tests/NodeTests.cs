using Microsoft.AspNetCore.Http;
using RuleGo.AI.Processors;
using RuleGo.Endpoints;
namespace RuleGo.AI.Tests;

public sealed class NodeTests
{
    static NodeTests() => AiComponents.Register();

    [Fact]
    public async Task Llm_SendsPromptsAndStripsThink()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Text("<think>hmm</think>Paris"));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/llm", new Dict
        {
            ["url"] = llm.Url, ["key"] = "k", ["model"] = "m1", ["systemPrompt"] = "geo bot",
            ["messages"] = new List<object?> { new Dict { ["role"] = "user", ["content"] = "capital of ${msg.country}?" } },
        }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("{\"country\":\"France\"}", DataTypes.Json));
            Assert.Null(err);
            Assert.Equal("Paris", msg.GetData());
            Assert.Equal(DataTypes.Text, msg.DataType);
            var sent = JsonNode.Parse(llm.Requests.First().Body)!;
            Assert.Equal("m1", sent["model"]!.GetValue<string>());
            Assert.Equal("geo bot", sent["messages"]![0]!["content"]!.GetValue<string>());
            Assert.Equal("capital of France?", sent["messages"]![1]!["content"]!.GetValue<string>());
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Llm_JsonMode_DropsFence()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Text("```json\n{\"a\":1}\n```"));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/llm", new Dict
        {
            ["url"] = llm.Url, ["key"] = "k", ["model"] = "m", ["messages"] = new List<object?> { new Dict { ["role"] = "user", ["content"] = "json please" } },
            ["params"] = new Dict { ["responseFormat"] = "json_object" },
        }));
        try
        {
            var (msg, err, _) = await T.Run(e, T.Msg("x"));
            Assert.Null(err);
            Assert.Equal("{\"a\":1}", msg.GetData().Trim());
            Assert.Equal(DataTypes.Json, msg.DataType);
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Llm_ServerError_GoesToFailure()
    {
        await using var server = await FakeServer.StartAsync(async (http, _) => { http.Response.StatusCode = 400; await http.Response.WriteAsync("{\"error\":{\"message\":\"bad model\"}}"); });
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/llm", new Dict { ["url"] = server.Url, ["key"] = "k", ["model"] = "m", ["messages"] = new List<object?> { new Dict { ["role"] = "user", ["content"] = "q" } } }));
        try
        {
            var (_, err, rel) = await T.Run(e, T.Msg("x"));
            Assert.Equal(RelationTypes.Failure, rel);
            Assert.Contains("bad model", err!.Message);
        }
        finally { T.Del(id); }
    }

    private static List<object?> Intents() =>
    [
        new Dict { ["name"] = "weather", ["description"] = "weather questions" },
        new Dict { ["name"] = "music", ["description"] = "play music" },
    ];

    [Theory]
    [InlineData("```\nweather\n```", "weather", "weather")]
    [InlineData("\"music\"", "music", "music")]
    [InlineData("cooking", "other", "Default")]
    public async Task Intent_RoutesByModelAnswer(string answer, string intent, string relation)
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Text(answer));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/intent", new Dict { ["url"] = llm.Url, ["key"] = "k", ["model"] = "m", ["intents"] = Intents(), ["defaultIntent"] = "other" }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("will it rain?"));
            Assert.Null(err);
            Assert.Equal(intent, msg.Metadata.GetValue("intent"));
            Assert.Equal(relation, rel);
            var system = JsonNode.Parse(llm.Requests.First().Body)!["messages"]![0]!["content"]!.GetValue<string>();
            Assert.Contains("- weather: weather questions", system);
        }
        finally { T.Del(id); }
    }

    /// <summary>Embeds texts mentioning rain/weather as [1,0], music/song as [0,1], anything else as [0.6,0.8].</summary>
    private static Task<FakeServer> FakeEmbeddings() => FakeServer.StartAsync(async (http, body) =>
    {
        var inputs = ((JsonArray)JsonNode.Parse(body)!["input"]!).Select(n => n!.GetValue<string>().ToLowerInvariant()).ToList();
        var data = new JsonArray([.. inputs.Select((t, i) =>
        {
            double[] v = t.Contains("rain") || t.Contains("weather") ? [1, 0] : t.Contains("music") || t.Contains("song") ? [0, 1] : [0.6, 0.8];
            return (JsonNode)new JsonObject { ["index"] = i, ["embedding"] = new JsonArray([.. v.Select(x => (JsonNode)x)]) };
        })]);
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(new JsonObject { ["data"] = data }.ToJsonString());
    });

    [Theory]
    [InlineData("is it going to rain", "weather", "weather")]
    [InlineData("play a song", "music", "music")]
    [InlineData("hello there", "other", "Default")]
    public async Task LocalIntent_MatchesByEmbedding(string input, string intent, string relation)
    {
        await using var emb = await FakeEmbeddings();
        var id = T.Id();
        var intents = new List<object?>
        {
            new Dict { ["name"] = "weather", ["description"] = "weather forecast", ["examples"] = new List<object?> { "will it rain" } },
            new Dict { ["name"] = "music", ["description"] = "music player", ["examples"] = new List<object?> { "play a song" } },
        };
        var e = T.New(id, T.Chain(id, "ai/localIntent", new Dict { ["url"] = emb.Url + "/v1/embeddings", ["model"] = "bge", ["intents"] = intents, ["threshold"] = 0.9, ["defaultIntent"] = "other" }));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg(input));
            Assert.Null(err);
            Assert.Equal(intent, msg.Metadata.GetValue("intent"));
            Assert.Equal(relation, rel);
        }
        finally { T.Del(id); }
    }

    private static (Exchange Ex, MessageBase Out) Exchange(RuleMsg? msg, Exception? err = null, string inHeader = "")
    {
        var @in = new MessageBase();
        if (inHeader.Length > 0) @in.SetHeader("X-Stream-Protocol", inHeader);
        var @out = new MessageBase();
        @out.SetMsg(msg);
        @out.Error = err;
        return (new Exchange(@in, @out), @out);
    }

    private static RuleMsg Md(string data, params (string K, string V)[] kv)
    {
        var m = T.Msg(data);
        foreach (var (k, v) in kv) m.Metadata.PutValue(k, v);
        return m;
    }

    private static string Body(MessageBase m) => Encoding.UTF8.GetString(m.Body());

    [Fact]
    public void Processor_FullResponse_IsChatCompletion()
    {
        var (ex, o) = Exchange(Md("answer", ("model", "gpt"), ("prompt_tokens", "3"), ("completion_tokens", "2"), ("total_tokens", "5"), ("cached_tokens", "1")));
        Assert.True(OpenAiStreaming.Process(new Router(), ex));
        var j = JsonNode.Parse(Body(o))!;
        Assert.Equal("chat.completion", j["object"]!.GetValue<string>());
        Assert.Equal("gpt", j["model"]!.GetValue<string>());
        Assert.StartsWith("chatcmpl-", j["id"]!.GetValue<string>());
        Assert.Equal("answer", j["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal(5, j["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(1, j["usage"]!["prompt_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal("application/json", o.GetHeader("Content-Type"));
    }

    [Fact]
    public void Processor_ChunkAndCompletion_AreSse()
    {
        var (ex, o) = Exchange(Md("hel", ("chunk", "true"), ("id", "abc"), ("reasoning_content", "r")));
        OpenAiStreaming.Process(new Router(), ex);
        Assert.Equal("text/event-stream", o.GetHeader("Content-Type"));
        var body = Body(o);
        Assert.StartsWith("data: ", body);
        Assert.EndsWith("\n\n", body);
        var j = JsonNode.Parse(body[6..])!;
        Assert.Equal("abc", j["id"]!.GetValue<string>());
        Assert.Equal("rulego-model", j["model"]!.GetValue<string>());
        Assert.Equal("hel", j["choices"]![0]!["delta"]!["content"]!.GetValue<string>());
        Assert.Equal("r", j["choices"]![0]!["delta"]!["reasoning_content"]!.GetValue<string>());

        (ex, o) = Exchange(Md("", ("stream_completed", "true"), ("total_tokens", "9")));
        OpenAiStreaming.Process(new Router(), ex);
        var events = Body(o).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, events.Length);
        Assert.Equal("stop", JsonNode.Parse(events[0][6..])!["choices"]![0]!["finish_reason"]!.GetValue<string>());
        Assert.Equal(9, JsonNode.Parse(events[0][6..])!["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal("data: [DONE]", events[1]);
    }

    [Fact]
    public void Processor_ToolCallChunks_OnlyForAgui_FullContentSkippedOnStream()
    {
        var call = Md("{\"id\":\"t1\"}", ("chunk", "true"), ("tool_call", "true"));
        var (ex, o) = Exchange(call);
        OpenAiStreaming.Process(new Router(), ex);
        Assert.Empty(o.Body());
        (ex, o) = Exchange(call, inHeader: "agui");
        OpenAiStreaming.Process(new Router(), ex);
        Assert.Equal("t1", JsonNode.Parse(Body(o)[6..])!["choices"]![0]!["delta"]!["tool_calls"]![0]!["id"]!.GetValue<string>());
        (ex, o) = Exchange(Md("all", ("stream", "true"), ("full_content", "true")));
        OpenAiStreaming.Process(new Router(), ex);
        Assert.Empty(o.Body());
    }

    [Fact]
    public void Processor_Errors()
    {
        var (ex, o) = Exchange(null, new RuleGoException("nope"));
        OpenAiStreaming.Process(new Router(), ex);
        var j = JsonNode.Parse(Body(o))!;
        Assert.Equal("invalid_request_error", j["error"]!["type"]!.GetValue<string>());
        Assert.Equal("nope", j["error"]!["message"]!.GetValue<string>());
        (ex, o) = Exchange(null, new RuleGoException("cut"));
        o.SetHeader("Content-Type", "text/event-stream");
        OpenAiStreaming.Process(new Router(), ex);
        Assert.Equal("stream_error", JsonNode.Parse(Body(o)[6..])!["error"]!["type"]!.GetValue<string>());
    }
}
