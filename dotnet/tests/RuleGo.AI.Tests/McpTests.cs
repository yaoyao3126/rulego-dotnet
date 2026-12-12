using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using RuleGo.AI.Endpoints;
using RuleGo.AI.Mcp;
using RuleGo.AI.Tools;
using RuleGo.Endpoints;
namespace RuleGo.AI.Tests;

/// <summary>A streamable-HTTP MCP server with tools "echo" (text) and "boom" (isError); replies as JSON or SSE.</summary>
internal static class FakeMcp
{
    public static Task<FakeServer> StartAsync(bool sse = false) => FakeServer.StartAsync(async (http, body) =>
    {
        if (http.Request.Method != "POST") { http.Response.StatusCode = 200; return; }
        var req = (JsonObject)JsonNode.Parse(body)!;
        if (req["id"] is null) { http.Response.StatusCode = 202; return; }
        var method = req["method"]!.GetValue<string>();
        JsonObject result = method switch
        {
            "initialize" => new JsonObject { ["protocolVersion"] = req["params"]!["protocolVersion"]!.GetValue<string>(), ["capabilities"] = new JsonObject(), ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" } },
            "tools/list" => new JsonObject
            {
                ["tools"] = new JsonArray(
                    new JsonObject { ["name"] = "echo", ["description"] = "echo back", ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } } } },
                    new JsonObject { ["name"] = "boom", ["description"] = "fails", ["inputSchema"] = new JsonObject { ["type"] = "object" } }),
            },
            "tools/call" when req["params"]!["name"]!.GetValue<string>() == "boom" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "kaput" }), ["isError"] = true },
            "tools/call" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "echo:" + req["params"]!["arguments"]!.ToJsonString() }) },
            _ => [],
        };
        if (method == "initialize") http.Response.Headers["Mcp-Session-Id"] = "s-1";
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = req["id"]!.DeepClone(), ["result"] = result }.ToJsonString();
        if (sse)
        {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync("event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}\n\n");
            await http.Response.WriteAsync("event: message\ndata: " + reply + "\n\n");
        }
        else
        {
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(reply);
        }
    });

    public static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

/// <summary>Serves fixed tool definitions; calls return "name:args".</summary>
internal sealed class StubProvider : IMcpToolProvider
{
    public IReadOnlyList<McpToolDefinition> ListToolDefinitions() =>
        [new("weather", "gets weather", """{"type":"object","properties":{"city":{"type":"string"}}}"""), new("other", "x", """{"type":"object"}""")];
    public Task<string> CallToolAsync(Context ctx, string toolName, Dict args) => Task.FromResult(toolName + ":" + GoJson.Serialize(args));
}

public sealed class McpTests
{
    static McpTests() => AiComponents.Register();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Client_Http_InitializesListsAndCalls(bool sse)
    {
        await using var server = await FakeMcp.StartAsync(sse);
        await using var c = await McpClient.ConnectAsync(server.Url + "/mcp", "t", "1", T.Ct);
        var tools = await c.ListToolsAsync(T.Ct);
        Assert.Equal(["echo", "boom"], tools.Select(t => t.Name));
        var r = await c.CallToolAsync("echo", new Dict { ["text"] = "hi" }, T.Ct);
        Assert.Equal("echo:{\"text\":\"hi\"}", McpClient.FormatResult(r));
        var err = Assert.Throws<McpException>(() => McpClient.FormatResult(c.CallToolAsync("boom", [], T.Ct).Result));
        Assert.Equal("MCP 工具错误: kaput", err.Message);
        var reqs = server.Requests.ToList();
        Assert.Contains(reqs, q => q.Body.Contains("\"notifications/initialized\""));
        var init = JsonNode.Parse(reqs[0].Body)!;
        Assert.Equal(McpClient.ProtocolVersion, init["params"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("t", init["params"]!["clientInfo"]!["name"]!.GetValue<string>());
        Assert.All(reqs.Skip(1).Where(q => q.Method == "POST"), q => Assert.Equal("s-1", q.Headers.GetValueOrDefault("Mcp-Session-Id")));
    }

    [Fact]
    public async Task Client_Stdio_TalksToAChildProcess()
    {
        var dir = T.TempDir();
        var script = Path.Combine(dir, "srv.py");
        await File.WriteAllTextAsync(script, """
            import sys, json
            for line in sys.stdin:
                m = json.loads(line)
                if 'id' not in m: continue
                if m['method'] == 'initialize': r = {'protocolVersion': m['params']['protocolVersion'], 'capabilities': {}, 'serverInfo': {'name': 'py', 'version': '1'}}
                elif m['method'] == 'tools/list': r = {'tools': [{'name': 'add', 'description': 'adds', 'inputSchema': {'type': 'object'}}]}
                elif m['method'] == 'tools/call': a = m['params']['arguments']; r = {'content': [{'type': 'text', 'text': str(a['a'] + a['b'])}]}
                else: r = {}
                print(json.dumps({'jsonrpc': '2.0', 'id': m['id'], 'result': r}), flush=True)
            """, T.Ct);
        await using var c = await McpClient.ConnectAsync($"python3 \"{script}\"", "t", "1", T.Ct);
        Assert.Equal("add", Assert.Single(await c.ListToolsAsync(T.Ct)).Name);
        Assert.Equal("5", McpClient.FormatResult(await c.CallToolAsync("add", new Dict { ["a"] = 2L, ["b"] = 3L }, T.Ct)));
    }

    [Fact]
    public void ParseCommand_HonoursQuotes()
    {
        Assert.Equal(["npx", "-y", "my server", "--opt=a b"], McpClient.ParseCommand("npx  -y 'my server' \"--opt=a b\""));
        Assert.Empty(McpClient.ParseCommand("   "));
        var ex = Assert.Throws<McpException>(() => McpClient.Create("  "));
        Assert.Equal("无效的 MCP 命令:   ", ex.Message);
    }

    [Fact]
    public void MatchTool_EmptyStarOrExact()
    {
        Assert.True(McpTools.MatchTool("a", null));
        Assert.True(McpTools.MatchTool("a", ["*"]));
        Assert.True(McpTools.MatchTool("a", ["b", "a"]));
        Assert.False(McpTools.MatchTool("a", ["b"]));
    }

    [Fact]
    public void FormatResult_StructuredAndOtherContent()
    {
        var r = new McpCallResult([new JsonObject { ["type"] = "text", ["text"] = "t" }, new JsonObject { ["type"] = "resource", ["uri"] = "u" }], false, new JsonObject { ["b"] = 1, ["a"] = 2 });
        Assert.Equal("t\n{\"type\":\"resource\",\"uri\":\"u\"}\nstructured:\n{\"a\":2,\"b\":1}", McpClient.FormatResult(r, structured: true));
        Assert.Equal("MCP 工具错误: 未知错误", Assert.Throws<McpException>(() => McpClient.FormatResult(new McpCallResult([], true, null))).Message);
    }

    [Fact]
    public async Task ClientNode_CallsConfiguredTool_AndBecomesProvider()
    {
        await using var server = await FakeMcp.StartAsync();
        var id = T.Id();
        var config = T.Config();
        config.Udf = [];
        var e = T.New(id, T.Chain(id, "ai/mcpClient", new Dict { ["server"] = server.Url, ["toolName"] = "${metadata.tool}", ["args"] = "{\"text\":\"${msg.q}\"}" }), config);
        try
        {
            var md = new Metadata();
            md.PutValue("tool", "echo");
            var (msg, err, rel) = await T.Run(e, T.Msg("{\"q\":\"yo\"}", DataTypes.Json, md));
            Assert.Null(err);
            Assert.Equal("echo:{\"text\":\"yo\"}", msg.GetData());
            var provider = Assert.IsAssignableFrom<IMcpToolProvider>(config.GetUdf(Keys.McpToolProvider));
            Assert.Equal(["echo", "boom"], provider.ListToolDefinitions().Select(d => d.Name));
            md.PutValue("tool", "boom");
            (_, err, rel) = await T.Run(e, T.Msg("{}", DataTypes.Json, md));
            Assert.Equal(RelationTypes.Failure, rel);
            Assert.Contains("MCP 工具错误: kaput", err!.Message);
            md.PutValue("tool", "missing");
            (_, err, _) = await T.Run(e, T.Msg("{}", DataTypes.Json, md));
            Assert.EndsWith("MCP tool not found: missing", err!.Message);
        }
        finally { T.Del(id); }
    }

    [Fact]
    public async Task ClientNode_NoToolName_Fails()
    {
        var id = T.Id();
        var e = T.New(id, T.Chain(id, "ai/mcpClient", new Dict { ["server"] = "http://127.0.0.1:1" }));
        try
        {
            var (_, err, _) = await T.Run(e, T.Msg("x"));
            Assert.EndsWith("mcpClient: toolName is empty, set config.toolName or metadata.mcpToolName", err!.Message);
        }
        finally { T.Del(id); }
        Assert.Contains("mcpClient server config is empty", Assert.ThrowsAny<Exception>(() => T.New(T.Id(), T.Chain("x", "ai/mcpClient", []))).Message);
    }

    [Fact]
    public async Task Agent_McpSelfAndRemoteTools()
    {
        await using var mcp = await FakeMcp.StartAsync();
        await using var llm = await FakeLlm.StartAsync(new FakeLlm.Reply("", [("c1", "weather", "{\"city\":\"Paris\"}"), ("c2", "echo", "{\"text\":\"z\"}")]), FakeLlm.Text("sunny"));
        var config = T.Config();
        config.RegisterUdf(Keys.McpToolProvider, new StubProvider());
        var id = T.Id();
        var tools = new List<object?>
        {
            new Dict { ["type"] = "mcp", ["config"] = new Dict { ["server"] = "self", ["tools"] = new List<object?> { "weather" } } },
            new Dict { ["type"] = "mcp", ["config"] = new Dict { ["server"] = mcp.Url } },
        };
        var e = T.New(id, T.Chain(id, "ai/agent", new Dict { ["url"] = llm.Url, ["model"] = "gpt-4o", ["tools"] = tools }), config);
        try
        {
            var (msg, err, _) = await T.Run(e, T.Msg("weather?"));
            Assert.Null(err);
            Assert.Equal("sunny", msg.GetData());
            var bodies = llm.Requests.Select(r => JsonNode.Parse(r.Body)!).ToList();
            Assert.Equal(["weather", "echo", "boom"], ((JsonArray)bodies[0]["tools"]!).Select(t => t!["function"]!["name"]!.GetValue<string>()));
            var results = ((JsonArray)bodies[1]["messages"]!).Where(m => m!["role"]!.GetValue<string>() == "tool").Select(m => m!["content"]!.GetValue<string>()).ToList();
            Assert.Equal(["weather:{\"city\":\"Paris\"}", "echo:{\"text\":\"z\"}"], results);
        }
        finally { T.Del(id); }
    }

    [Fact]
    public void Agent_McpSelf_WithoutProvider_FailsInit()
    {
        var id = T.Id();
        var tools = new List<object?> { new Dict { ["type"] = "mcp", ["config"] = new Dict { ["server"] = "self" } } };
        var ex = Assert.ThrowsAny<Exception>(() => T.New(id, T.Chain(id, "ai/agent", new Dict { ["url"] = "http://127.0.0.1:1", ["model"] = "m", ["tools"] = tools })));
        Assert.Contains("mcp_tool_provider 未在 RuleConfig UDF 中注册，self 模式无法使用", ex.Message);
    }

    [Fact]
    public async Task RegistryProvider_ServesRegisteredTools()
    {
        ToolRegistry.Default.Register(EchoTool.Instance);
        var p = ToolRegistry.Default.AsMcpToolProvider();
        Assert.Contains(p.ListToolDefinitions(), d => d.Name == "test_echo");
        Assert.Equal("ECHO:Q", await p.CallToolAsync(Context.Background, "test_echo", new Dict { ["text"] = "q" }));
        await Assert.ThrowsAsync<RuleGoException>(() => p.CallToolAsync(Context.Background, "nope", []));
    }

    /// <summary>Reads SSE events from an open stream.</summary>
    private sealed class SseReader(Stream s) : IDisposable
    {
        private readonly StreamReader _r = new(s);
        public void Dispose() => _r.Dispose();

        public async Task<(string Event, string Data)> NextAsync()
        {
            string ev = "", data = "";
            while (await _r.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) is { } line)
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) ev = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
                else if (line.Length == 0 && data.Length > 0) return (ev, data);
            }
            throw new EndOfStreamException();
        }
    }

    [Fact]
    public async Task ServerEndpoint_ServesChainAsTool_OverSse()
    {
        var chainId = T.Id();
        T.New(chainId, T.Chain(chainId, "jsTransform", new Dict { ["jsScript"] = "return {'msg': 'hi ' + msg.name, 'metadata': metadata, 'msgType': msgType};" }));
        var port = FakeMcp.FreePort();
        var ep = new McpServerEndpoint();
        ep.Init(T.Config(), new Configuration { ["server"] = $"127.0.0.1:{port}", ["basePath"] = "/mcp", ["name"] = "srv" });
        var router = new Router();
        router.From("greet").To(chainId);
        ep.AddRouter(router, "greets people", "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}}}");
        var router2 = new Router();
        router2.From("raw").To(chainId);
        ep.AddRouter(router2);
        await ep.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var resp = await http.GetAsync("/mcp/sse", HttpCompletionOption.ResponseHeadersRead, T.Ct);
            Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
            using var sse = new SseReader(await resp.Content.ReadAsStreamAsync(T.Ct));
            var (ev, endpoint) = await sse.NextAsync();
            Assert.Equal("endpoint", ev);
            Assert.StartsWith("/mcp/message?sessionId=", endpoint);

            async Task<JsonNode> Rpc(int id, string method, JsonObject? p = null)
            {
                var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p ?? [] };
                using var post = await http.PostAsync(endpoint, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Accepted, post.StatusCode);
                var (_, data) = await sse.NextAsync();
                var reply = JsonNode.Parse(data)!;
                Assert.Equal(id, reply["id"]!.GetValue<int>());
                return reply;
            }

            var init = await Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26" });
            Assert.Equal("2025-03-26", init["result"]!["protocolVersion"]!.GetValue<string>());
            Assert.Equal("srv", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
            var list = await Rpc(2, "tools/list");
            var tools = (JsonArray)list["result"]!["tools"]!;
            Assert.Equal(["greet", "raw"], tools.Select(t => t!["name"]!.GetValue<string>()));
            Assert.Equal("greets people", tools[0]!["description"]!.GetValue<string>());
            Assert.Equal("input param: name", tools[1]!["inputSchema"]!["properties"]!["name"]!["description"]!.GetValue<string>());
            Assert.Equal("name", tools[1]!["inputSchema"]!["required"]![0]!.GetValue<string>());
            var call = await Rpc(3, "tools/call", new JsonObject { ["name"] = "greet", ["arguments"] = new JsonObject { ["name"] = "Ann" } });
            Assert.Equal("hi Ann", call["result"]!["content"]![0]!["text"]!.GetValue<string>());
            var missing = await Rpc(4, "tools/call", new JsonObject { ["name"] = "nope" });
            Assert.Equal(-32602, missing["error"]!["code"]!.GetValue<int>());
            Assert.Equal(-32601, (await Rpc(5, "bogus"))["error"]!["code"]!.GetValue<int>());
            using var bad = await http.PostAsync("/mcp/message?sessionId=nope", new StringContent("{}"), T.Ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            ep.RemoveRouter("raw");
            Assert.Equal(["greet"], ((JsonArray)(await Rpc(6, "tools/list"))["result"]!["tools"]!).Select(t => t!["name"]!.GetValue<string>()));
        }
        finally
        {
            ep.Destroy();
            T.Del(chainId);
        }
    }
}
