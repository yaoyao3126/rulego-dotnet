using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
namespace RuleGo.AI.Tests;

/// <summary>A local HTTP server whose every request goes to one handler; requests are recorded with their bodies.</summary>
internal sealed class FakeServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ConcurrentQueue<(string Method, string Path, string Body, Dictionary<string, string> Headers)> Requests { get; } = new();
    public string Url { get; }

    private FakeServer(WebApplication app, string url) { _app = app; Url = url; }

    public static async Task<FakeServer> StartAsync(Func<HttpContext, string, Task> handler)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = b.Build();
        FakeServer? self = null;
        app.Run(async http =>
        {
            using var r = new StreamReader(http.Request.Body);
            var body = await r.ReadToEndAsync();
            self!.Requests.Enqueue((http.Request.Method, http.Request.Path.Value ?? "", body, http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            await handler(http, body);
        });
        await app.StartAsync();
        var addr = app.Urls.First();
        self = new FakeServer(app, addr);
        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>An OpenAI-compatible chat server answering from a script: each request gets the next reply.</summary>
internal static class FakeLlm
{
    public sealed record Reply(string Content = "", (string Id, string Name, string Args)[]? Calls = null, int Prompt = 10, int Completion = 5);

    public static Reply Text(string s) => new(s);
    public static Reply Call(string name, string args, string id = "call_1") => new("", [(id, name, args)]);

    /// <summary>Serves the replies in order (the last repeats); stream requests get SSE chunks.</summary>
    public static Task<FakeServer> StartAsync(params Reply[] replies) => StartAsync(null, replies);

    /// <summary>As above, but a request that <paramref name="refuse"/> gives an error for gets that and uses up no reply.</summary>
    public static Task<FakeServer> StartAsync(Func<JsonObject, (int Status, string Message)?>? refuse, params Reply[] replies)
    {
        var n = 0;
        return FakeServer.StartAsync(async (http, body) =>
        {
            var req = JsonNode.Parse(body.Length > 0 ? body : "{}") as JsonObject ?? [];
            if (refuse?.Invoke(req) is var (status, message))
            {
                http.Response.StatusCode = status;
                await http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["message"] = message } }.ToJsonString());
                return;
            }
            var i = Math.Min(Interlocked.Increment(ref n) - 1, replies.Length - 1);
            var reply = replies[i];
            var usage = new JsonObject { ["prompt_tokens"] = reply.Prompt, ["completion_tokens"] = reply.Completion, ["total_tokens"] = reply.Prompt + reply.Completion };
            JsonArray Calls(bool delta) => new([.. (reply.Calls ?? []).Select((c, k) =>
            {
                var o = new JsonObject { ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Args } };
                if (delta) o["index"] = k;
                return (JsonNode)o;
            })]);
            var finish = reply.Calls is { Length: > 0 } ? "tool_calls" : "stop";
            if (req["stream"]?.GetValue<bool>() == true)
            {
                http.Response.ContentType = "text/event-stream";
                async Task Send(JsonObject delta, string? fin, JsonObject? u = null)
                {
                    var chunk = new JsonObject { ["id"] = "c", ["object"] = "chat.completion.chunk", ["model"] = "m", ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = fin }) };
                    if (u is not null) chunk["usage"] = u;
                    await http.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n");
                    await http.Response.Body.FlushAsync();
                }
                if (reply.Calls is { Length: > 0 }) await Send(new JsonObject { ["role"] = "assistant", ["tool_calls"] = Calls(true) }, null);
                foreach (var part in Split(reply.Content)) await Send(new JsonObject { ["content"] = part }, null);
                await Send([], finish, usage);
                await http.Response.WriteAsync("data: [DONE]\n\n");
                return;
            }
            var msg = new JsonObject { ["role"] = "assistant", ["content"] = reply.Content };
            if (reply.Calls is { Length: > 0 }) msg["tool_calls"] = Calls(false);
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(new JsonObject
            {
                ["id"] = "x", ["object"] = "chat.completion", ["model"] = req["model"]?.GetValue<string>() ?? "m",
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = msg, ["finish_reason"] = finish }), ["usage"] = usage,
            }.ToJsonString());
        });
    }

    private static IEnumerable<string> Split(string s)
    {
        for (var i = 0; i < s.Length; i += 4) yield return s.Substring(i, Math.Min(4, s.Length - i));
    }
}

internal static class T
{
    public static string Id() => Str.RandomStr(10);
    public static CancellationToken Ct => TestContext.Current.CancellationToken;
    public static Config Config() => RuleEngine.NewConfig();

    public static IRuleEngine New(string id, string dsl, Config? config = null) => RuleEnginePool.Default.New(id, dsl, Options.WithConfig(config ?? Config()));

    /// <summary>A one-node chain around the node.</summary>
    public static string Chain(string id, string type, Dict configuration, string? extraNodes = null, string connections = "") =>
        "{\"ruleChain\":{\"id\":\"" + id + "\",\"name\":\"" + id + "\"},\"metadata\":{\"nodes\":[" +
        GoJson.Serialize(new Dict { ["id"] = "n1", ["type"] = type, ["name"] = "n1", ["configuration"] = configuration }) + (extraNodes is null ? "" : "," + extraNodes) +
        "],\"connections\":[" + connections + "]}}";

    public static async Task<(RuleMsg Msg, Exception? Err, string Relation)> Run(IRuleEngine e, RuleMsg msg)
    {
        var tcs = new TaskCompletionSource<(RuleMsg, Exception?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(msg, Options.OnEnd((_, m, err, r) => tcs.TrySetResult((m, err, r))));
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>Every ending of the run, until all nodes completed.</summary>
    public static async Task<List<(RuleMsg Msg, Exception? Err, string Relation)>> RunAll(IRuleEngine e, RuleMsg msg)
    {
        var ends = new ConcurrentQueue<(RuleMsg, Exception?, string)>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.OnMsg(msg, Options.OnEnd((_, m, err, r) => ends.Enqueue((m.Copy(), err, r))), Options.OnAllNodeCompleted(() => done.TrySetResult()));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return [.. ends];
    }

    public static void Del(string id) => RuleEnginePool.Default.Del(id);

    public static RuleMsg Msg(string data, string dataType = DataTypes.Text, Metadata? md = null) => RuleMsg.New(0, "TEST", dataType, md, data);

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "rulego-ai-tests", Id());
        Directory.CreateDirectory(d);
        return d;
    }
}
