using Microsoft.AspNetCore.Http;
using RuleGo.AI.Aspects;
using RuleGo.AI.Llm;
using RuleGo.AI.Session;
using RuleGo.AI.Tools;
using RuleGo.AI.Utils;
namespace RuleGo.AI.Tests;

/// <summary>Returns an image the way an MCP tool does: a placeholder text, and the image in the run's sink.</summary>
internal sealed class ShotTool : IInvokableTool
{
    private int _count;
    public ToolInfo Info(Context ctx) => new("test_shot", "takes a screenshot");
    public Task<string> InvokeAsync(Context ctx, string arguments)
    {
        var url = $"data:image/png;base64,c2hvd{Interlocked.Increment(ref _count):D4}";
        return Task.FromResult("[图片: image/png]\n" + ImageSink.Marker(ImageSink.Of(ctx)!.Add(url)));
    }
}

/// <summary>Images in ai/agent: from the user, from the node's configuration and from tools; models that refuse them.</summary>
public sealed class ImageTests
{
    private const string A = "https://example.com/a.png", B = "https://example.com/b.png";

    static ImageTests()
    {
        AiComponents.Register();
        ToolRegistry.Default.Register(new ShotTool());
    }

    private static FakeLlm.Reply Shot => FakeLlm.Call("test_shot", "{}");
    private static readonly FakeLlm.Reply Answer = FakeLlm.Text("answer");

    /// <summary>A model name no other test uses: what the process learns about a model outlives a test.</summary>
    private static string NewModel() => "m-" + T.Id().ToLowerInvariant();

    private static Dict Conf(FakeServer llm, string model, params object[] tools) =>
        new() { ["url"] = llm.Url, ["key"] = "k", ["model"] = model, ["maxStep"] = 10, ["maxRetries"] = 1, ["tools"] = tools.ToList() };

    private static Dict ShotConf(FakeServer llm, string model) => Conf(llm, model, "test_shot");

    /// <summary>Sends the messages one after the other to one chain; gives the last one's result.</summary>
    private static async Task<(RuleMsg Msg, Exception? Err, string Relation)> Run(Dict conf, params RuleMsg[] messages)
    {
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/agent", conf));
        try
        {
            (RuleMsg, Exception?, string) result = default;
            foreach (var msg in messages) result = (await T.RunAll(e, msg)).Last(x => x.Relation != RelationTypes.Stream || x.Err is not null);
            return result;
        }
        finally { T.Del(id); }
    }

    private static async Task Answers(Dict conf, params RuleMsg[] messages)
    {
        var (m, err, relation) = await Run(conf, messages);
        Assert.Null(err);
        Assert.Equal((RelationTypes.Success, "answer"), (relation, m.GetData()));
    }

    private static RuleMsg Go(params (string Key, string Value)[] metadata)
    {
        var md = new Metadata();
        foreach (var (k, v) in metadata) md.PutValue(k, v);
        return T.Msg("go", md: md);
    }

    private static List<JsonObject> Bodies(FakeServer s) => [.. s.Requests.Select(r => (JsonObject)JsonNode.Parse(r.Body)!)];
    private static JsonArray Messages(JsonObject body) => (JsonArray)body["messages"]!;

    private static List<string> ImagesOf(JsonNode? message) => message!["content"] is not JsonArray parts ? [] :
        [.. parts.Where(p => p!["type"]!.GetValue<string>() == "image_url").Select(p => p!["image_url"]!["url"]!.GetValue<string>())];

    private static bool HasImages(JsonObject body) => Messages(body).Any(m => ImagesOf(m).Count > 0);
    private static List<bool> ImagesPerRequest(FakeServer s) => [.. Bodies(s).Select(HasImages)];

    private static Func<JsonObject, (int, string)?> RefuseImages(int status = 400) => b => HasImages(b) ? (status, "no image input") : null;

    private static string Chat(params (string Role, object Content)[] messages) =>
        GoJson.Serialize(new Dict { ["messages"] = messages.Select(m => (object?)new Dict { ["role"] = m.Role, ["content"] = m.Content }).ToList() });

    private static List<object?> TextAndImage(string text, string url) =>
        [new Dict { ["type"] = "text", ["text"] = text }, new Dict { ["type"] = "image_url", ["image_url"] = new Dict { ["url"] = url } }];

    [Theory]
    [InlineData("gpt-4o")]
    [InlineData("glm-5")] // listed as text-only
    [InlineData("glm-5v-turbo")] // reads images, but its name contains a text-only one
    public async Task UserImage_GoesToTheModel_WhateverItsName(string model)
    {
        await using var llm = await FakeLlm.StartAsync(Answer);
        await Answers(Conf(llm, model), T.Msg(Chat(("user", TextAndImage("what is this", A))), DataTypes.Json));
        Assert.Equal([A], ImagesOf(Assert.Single(Messages(Assert.Single(Bodies(llm))))));
    }

    [Fact]
    public async Task UserImage_TheModelRefuses_IsReported()
    {
        await using var llm = await FakeLlm.StartAsync(RefuseImages(), Answer);
        var model = NewModel();
        var (_, err, relation) = await Run(Conf(llm, model), T.Msg(Chat(("user", TextAndImage("what is this", A))), DataTypes.Json));
        Assert.Equal(RelationTypes.Failure, relation);
        Assert.Contains("no image input", err!.Message);
        Assert.Equal([true], ImagesPerRequest(llm));
        Assert.False(ImageRejections.Default.Contains(model));
    }

    [Fact]
    public async Task OldVisionModelSetting_IsIgnored()
    {
        await using var llm = await FakeLlm.StartAsync(Answer);
        var conf = Conf(llm, "gpt-4o");
        conf["visionModel"] = false;
        await Answers(conf, T.Msg(Chat(("user", TextAndImage("what is this", A))), DataTypes.Json));
        Assert.Equal([true], ImagesPerRequest(llm));
    }

    [Fact]
    public async Task NodeImages_AreAddedToTheLastUserMessage()
    {
        var file = Path.Combine(T.TempDir(), "c.png");
        await File.WriteAllBytesAsync(file, [1, 2, 3], T.Ct);
        await using var llm = await FakeLlm.StartAsync(Answer);
        var conf = Conf(llm, "m");
        conf["images"] = new List<object?> { "${metadata.img}", "", B, "${metadata.missing}", file, "/no/such/file.png" };
        var md = new Metadata();
        md.PutValue("img", A);
        await Answers(conf, T.Msg(Chat(("user", "first"), ("assistant", "reply"), ("user", "look again")), DataTypes.Json, md));
        var sent = Messages(Bodies(llm)[0]);
        Assert.Equal(["first", "reply"], sent.Take(2).Select(m => m!["content"]!.GetValue<string>()));
        Assert.Equal("look again", sent[2]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal([A, B, "data:image/png;base64,AQID"], ImagesOf(sent[2]));
        Assert.Equal(4, ((JsonArray)sent[2]!["content"]!).Count);
    }

    [Fact]
    public async Task NodeImages_WithTextInput_WithOwnImages_AndWithoutUserMessage()
    {
        await using var llm = await FakeLlm.StartAsync(Answer);
        var conf = Conf(llm, "m");
        conf["images"] = new List<object?> { B };
        await Answers(conf, T.Msg("describe"));
        await Answers(conf, T.Msg(Chat(("user", TextAndImage("both", A))), DataTypes.Json));
        await Answers(conf, T.Msg(Chat(("assistant", "hi")), DataTypes.Json));
        var last = Bodies(llm).Select(b => Messages(b).Last()).ToList();
        Assert.Equal("describe", last[0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal([B], ImagesOf(last[0]));
        Assert.Equal([A, B], ImagesOf(last[1]));
        Assert.Equal("hi", last[2]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolImage_IsShownAfterTheToolResult()
    {
        await using var llm = await FakeLlm.StartAsync(Shot, Answer);
        await Answers(ShotConf(llm, "glm-5"), Go());
        var sent = Messages(Bodies(llm)[1]);
        Assert.Equal(["user", "assistant", "tool", "user"], sent.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal("[图片: image/png]\n", sent[2]!["content"]!.GetValue<string>());
        Assert.StartsWith("data:image/png;base64,c2hvd", Assert.Single(ImagesOf(sent[3])), StringComparison.Ordinal);
        Assert.Equal(2, sent[3]!.AsObject().Count);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(400, true)]
    [InlineData(413, false)]
    [InlineData(422, false)]
    public async Task ToolImage_Refused_IsLeftOut_AndTheModelRemembered(int status, bool stream)
    {
        await using var llm = await FakeLlm.StartAsync(RefuseImages(status), Shot, Answer, Shot, Answer);
        var conf = ShotConf(llm, NewModel());
        for (var run = 0; run < 2; run++) await Answers(conf, Go(("stream", stream ? "true" : "")));
        // Asks for the tool; is refused with the image; answers without it. The second run does not try the image again.
        Assert.Equal([false, true, false, false, false], ImagesPerRequest(llm));
        Assert.Equal("[图片: image/png]\n", Messages(Bodies(llm)[2]).Last()!["content"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 1)]
    [InlineData(408, 1)]
    [InlineData(429, 2)] // the client's own retry, image included
    [InlineData(500, 2)]
    public async Task ToolImage_OtherErrors_AreNotBlamedOnTheImage(int status, int tries)
    {
        await using var llm = await FakeLlm.StartAsync(RefuseImages(status), Shot, Answer);
        var model = NewModel();
        var (_, err, _) = await Run(ShotConf(llm, model), Go());
        Assert.Contains($"{status}", err!.Message);
        Assert.Equal([false, .. Enumerable.Repeat(true, tries)], ImagesPerRequest(llm));
        Assert.False(ImageRejections.Default.Contains(model));
    }

    [Fact]
    public async Task ToolImage_FailsWithoutItToo_ReportsTheFirstError()
    {
        await using var llm = await FakeLlm.StartAsync(b => HasImages(b) ? (400, "first error") : Messages(b).Count > 1 ? (422, "second error") : null, Shot, Answer);
        var model = NewModel();
        var (_, err, _) = await Run(ShotConf(llm, model), Go());
        Assert.Contains("first error", err!.Message);
        Assert.Equal([false, true, false], ImagesPerRequest(llm));
        Assert.False(ImageRejections.Default.Contains(model));
    }

    [Fact]
    public async Task ToolImage_Refused_IsHeldAgainstTheModelThatRan()
    {
        // The session's model, not the node's.
        await using var llm = await FakeLlm.StartAsync(RefuseImages(), Shot, Answer);
        var (model, session, backup) = (NewModel(), NewModel(), NewModel());
        await Answers(ShotConf(llm, model), Go((AgentMeta.SessionModel, session)));
        Assert.True(ImageRejections.Default.Contains(session));
        Assert.False(ImageRejections.Default.Contains(model));

        // The failover endpoint's model, when that one answers.
        await using var down = await FakeLlm.StartAsync(_ => (500, "down"), Answer);
        await using var second = await FakeLlm.StartAsync(RefuseImages(), Shot, Answer);
        var conf = ShotConf(down, model);
        conf["failover"] = new List<object?> { new Dict { ["url"] = second.Url, ["model"] = backup } };
        await Answers(conf, Go());
        Assert.Equal([false, true, false], ImagesPerRequest(second));
        Assert.True(ImageRejections.Default.Contains(backup));
        Assert.False(ImageRejections.Default.Contains(model));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolImage_Refused_NeitherSwitchesNorSuspendsTheEndpoint(bool stream)
    {
        await using var first = await FakeLlm.StartAsync(RefuseImages(), Shot, Answer, Answer);
        await using var second = await FakeLlm.StartAsync(Answer);
        var conf = ShotConf(first, NewModel());
        conf["failover"] = new List<object?> { new Dict { ["url"] = second.Url, ["model"] = NewModel() } };
        await Answers(conf, Go(("stream", stream ? "true" : "")), Go(("stream", stream ? "true" : "")));
        Assert.Equal([false, true, false, false], ImagesPerRequest(first));
        Assert.Empty(second.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Router_RetryWithoutImages_ThatBreaksLater_ReportsItsOwnError(bool cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(T.Ct);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var llm = await FakeServer.StartAsync(async (http, body) =>
        {
            if (HasImages((JsonObject)JsonNode.Parse(body)!)) { http.Response.StatusCode = 400; return; }
            if (cancel) { await cts.CancelAsync(); return; }
            await http.Response.WriteAsync("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"part\"}}]}\n\n");
            await http.Response.Body.FlushAsync();
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            http.Abort();
        });
        var rejections = new ImageRejections();
        var router = new ChatRouter(TimeSpan.Zero) { Rejections = rejections };
        var request = new ChatRequest { Model = "m", Messages = [LlmMessage.User("hi"), new() { ToolImages = true, Parts = [LlmPart.OfImage(A)] }] };
        var got = new StringBuilder();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => router.StreamAsync([new(new OpenAiClient(llm.Url, "k") { MaxRetries = 0 })], request,
            d => { got.Append(d.Content); received.TrySetResult(); return ValueTask.CompletedTask; }, ct: cts.Token));
        Assert.Equal(cancel ? "" : "part", got.ToString());
        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Equal(0, Assert.IsType<LlmException>(error).Status);
        Assert.False(rejections.Contains("m"));
        Assert.Equal(2, request.Messages.Count);
    }

    [Fact]
    public void Rejections_ExpireAndAreSwept()
    {
        var now = DateTimeOffset.UnixEpoch;
        var r = new ImageRejections { Now = () => now };
        r.Add(" GLM-5 ");
        r.Add("  ");
        Assert.True(r.Contains("glm-5"));
        Assert.False(r.Contains("") || r.Contains("glm-5v"));
        now += ImageRejections.Ttl - TimeSpan.FromSeconds(1);
        Assert.True(r.Contains("glm-5"));
        r.Add("glm-5"); // starts over
        now += TimeSpan.FromMinutes(2);
        Assert.True(r.Contains("glm-5"));
        now += ImageRejections.Ttl;
        Assert.False(r.Contains("glm-5"));
        r.Add("other");
        Assert.Equal(1, r.Count);
        Parallel.For(0, 200, i => { r.Add("p" + i % 10); r.Contains("p" + i % 7); });
        Assert.Equal(11, r.Count);
    }

    /// <summary>References start at img-1 in every run, so one kept in the history must not show the new run's image.</summary>
    [Fact]
    public async Task History_OldImageReference_DoesNotShowANewImage()
    {
        var name = T.Id();
        AspectRegistry.Register(name, new SessionAspect(new SessionManager(new MemorySessionStorage())));
        try
        {
            await using var llm = await FakeLlm.StartAsync(Shot, Answer, Shot, Answer);
            await Answers(ShotConf(llm, "m"), Go((AgentMeta.LoadHistory, "true")), Go((AgentMeta.LoadHistory, "true")));
            var last = Messages(Bodies(llm).Last());
            Assert.Equal(2, last.Count(m => m!["role"]!.GetValue<string>() == "tool"));
            Assert.DoesNotContain("图片引用", last.ToString());
            Assert.Single(last, m => ImagesOf(m).Count > 0);
            Assert.NotEmpty(ImagesOf(last.Last()));
        }
        finally { AspectRegistry.Unregister(name); }
    }
}
