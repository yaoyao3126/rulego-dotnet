using RuleGo.AI.Tools;
namespace RuleGo.AI.Tests;

/// <summary>Echoes its "text" argument, upper-cased; records calls.</summary>
internal sealed class EchoTool : IInvokableTool
{
    public static readonly EchoTool Instance = new();
    public ConcurrentQueue<string> Calls { get; } = new();
    public ToolInfo Info(Context ctx) => new("test_echo", "echoes text", ToolSchema.Obj(["text"], ("text", ToolSchema.Prop("string", "text to echo"))));
    public Task<string> InvokeAsync(Context ctx, string arguments)
    {
        Calls.Enqueue(arguments);
        var d = GoJson.Parse(arguments) as Dict;
        return Task.FromResult("ECHO:" + (d?.GetValueOrDefault("text") as string ?? "").ToUpperInvariant());
    }
}

public sealed class AgentTests
{
    static AgentTests()
    {
        AiComponents.Register();
        ToolRegistry.Default.Register(EchoTool.Instance);
    }

    private static Dict AgentConf(FakeServer llm, params object[] tools) => new()
    {
        ["url"] = llm.Url, ["key"] = "k", ["model"] = "gpt-4o", ["systemPrompt"] = "you are helpful", ["tools"] = tools.ToList(), ["maxStep"] = 10,
    };

    private static List<JsonObject> Bodies(FakeServer s) => [.. s.Requests.Where(r => r.Method == "POST").Select(r => (JsonObject)JsonNode.Parse(r.Body)!)];

    [Fact]
    public async Task Agent_CallsBuiltinTool_ThenAnswers_WithLastCallsTokens()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Call("test_echo", "{\"text\":\"hi\"}"), new FakeLlm.Reply("done", Prompt: 30, Completion: 7));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/agent", AgentConf(llm, "test_echo")));
        try
        {
            var (msg, err, rel) = await T.Run(e, T.Msg("say hi"));
            Assert.Null(err);
            Assert.Equal(RelationTypes.Success, rel);
            Assert.Equal("done", msg.GetData());
            Assert.Equal("37", msg.Metadata.GetValue("total_tokens"));
            Assert.Equal("30", msg.Metadata.GetValue("prompt_tokens"));
            Assert.Equal("gpt-4o", msg.Metadata.GetValue("model"));
            var bodies = Bodies(llm);
            Assert.Equal(2, bodies.Count);
            var first = bodies[0];
            Assert.Equal("system", first["messages"]![0]!["role"]!.GetValue<string>());
            Assert.Equal("you are helpful", first["messages"]![0]!["content"]!.GetValue<string>());
            Assert.Equal("test_echo", first["tools"]![0]!["function"]!["name"]!.GetValue<string>());
            var second = (JsonArray)bodies[1]["messages"]!;
            var toolMsg = second.Last()!;
            Assert.Equal("tool", toolMsg["role"]!.GetValue<string>());
            Assert.Equal("call_1", toolMsg["tool_call_id"]!.GetValue<string>());
            Assert.Equal("ECHO:HI", toolMsg["content"]!.GetValue<string>());
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Agent_UnknownTool_ToldToTheModel()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Call("nope", "{}"), FakeLlm.Text("ok"));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/agent", AgentConf(llm, "test_echo")));
        try
        {
            var (msg, err, _) = await T.Run(e, T.Msg("x"));
            Assert.Null(err);
            Assert.Equal("ok", msg.GetData());
            var toolMsg = ((JsonArray)Bodies(llm)[1]["messages"]!).Last()!;
            Assert.Equal("错误：未知工具 'nope'，请使用已注册的工具。", toolMsg["content"]!.GetValue<string>());
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Agent_ExceedsMaxSteps_Fails()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Call("test_echo", "{\"text\":\"a\"}"));
        var id = T.Id();
        var conf = AgentConf(llm, "test_echo");
        conf["maxStep"] = 3;
        var e = T.New(id, T.Chain(id, "ai/agent", conf));
        try
        {
            var (_, err, rel) = await T.Run(e, T.Msg("loop"));
            Assert.Equal(RelationTypes.Failure, rel);
            Assert.Contains("react agent generate failed", err!.Message);
            Assert.Contains("exceeds max steps", err.Message);
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Agent_Stream_SendsChunks_ThenEnd_ThenFullContent()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Text("hello streaming world"));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/agent", AgentConf(llm)));
        try
        {
            var md = new Metadata();
            md.PutValue("stream", "true");
            var ends = await T.RunAll(e, T.Msg("hi", md: md));
            var stream = ends.Where(x => x.Relation == RelationTypes.Stream).ToList();
            var chunks = stream.Where(x => x.Msg.Metadata.GetValue("chunk") == "true").Select(x => x.Msg.GetData()).ToList();
            Assert.Equal("hello streaming world", string.Concat(chunks));
            Assert.Contains(stream, x => x.Msg.Metadata.GetValue("stream_completed") == "true" && x.Msg.GetData() == "");
            var final = Assert.Single(ends, x => x.Relation == RelationTypes.Success);
            Assert.Equal("hello streaming world", final.Msg.GetData());
            Assert.Equal("true", final.Msg.Metadata.GetValue("full_content"));
            Assert.Equal("15", final.Msg.Metadata.GetValue("total_tokens"));
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task Agent_RuleChainTool_RunsTheChain()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Call("lookup", "{\"x\":\"abc\"}"), FakeLlm.Text("final"));
        var sub = T.Id();
        var subDsl = T.Chain(sub, "jsTransform", new Dict { ["jsScript"] = "return {'msg': 'got ' + msg.x, 'metadata': metadata, 'msgType': msgType};" });
        T.New(sub, subDsl);
        var id = T.Id();
        var tool = new Dict { ["type"] = "rulechain", ["name"] = "lookup", ["description"] = "looks up", ["targetId"] = sub, ["parameters"] = "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}" };
        var e = T.New(id, T.Chain(id, "ai/agent", AgentConf(llm, tool)));
        try
        {
            var (msg, err, _) = await T.Run(e, T.Msg("q"));
            Assert.Null(err);
            Assert.Equal("final", msg.GetData());
            var toolMsg = ((JsonArray)Bodies(llm)[1]["messages"]!).Last()!;
            Assert.Equal("got abc", toolMsg["content"]!.GetValue<string>());
            Assert.Equal("x", Bodies(llm)[0]["tools"]![0]!["function"]!["parameters"]!["properties"]!.AsObject().First().Key);
        }
        finally { T.Del(id); T.Del(sub); }
    }

    [Fact]
    public async Task Agent_JsonMessagesInput_KeepsConversation()
    {
        await using var llm = await FakeLlm.StartAsync(FakeLlm.Text("4"));
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/agent", AgentConf(llm)));
        try
        {
            var body = "{\"messages\":[{\"role\":\"user\",\"content\":\"2+2?\"},{\"role\":\"assistant\",\"content\":\"\"},{\"role\":\"user\",\"content\":\"answer\"}]}";
            var (msg, err, _) = await T.Run(e, T.Msg(body, DataTypes.Json));
            Assert.Null(err);
            var sent = (JsonArray)Bodies(llm)[0]["messages"]!;
            Assert.Equal(["system", "user", "user"], sent.Select(m => m!["role"]!.GetValue<string>()));
            Assert.Equal("answer", sent[2]!["content"]!.GetValue<string>());
        }
        finally { T.Del(id); }
    }

    [Fact]
    public void Agent_Init_WithoutUrl_Fails()
    {
        var id = T.Id();
        var ex = Assert.ThrowsAny<Exception>(() => T.New(id, T.Chain(id, "ai/agent", new Dict { ["model"] = "m" })));
        Assert.Contains("URL is missing", ex.Message);
    }

    [Fact]
    public void Agent_Init_UnknownTool_Fails()
    {
        var id = T.Id();
        var ex = Assert.ThrowsAny<Exception>(() => T.New(id, T.Chain(id, "ai/agent", new Dict { ["url"] = "http://127.0.0.1:1", ["model"] = "m", ["tools"] = new List<object?> { "no_such_tool" } })));
        Assert.Contains("tool not found: no_such_tool", ex.Message);
    }
}
