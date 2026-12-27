using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using RuleGo.Types;
using RuleGo.Utils;
using Xunit;
using Dict = System.Collections.Generic.Dictionary<string, object?>;
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
namespace RuleGo.Server.Tests;

/// <summary>Runs the real server process against a temporary data directory.</summary>
public sealed class ServerProcess : IAsyncDisposable
{
    private static int _port = 19400;
    private readonly Process _process;
    public HttpClient Http { get; }
    public string DataDir { get; }
    public int Port { get; }
    public string Base => $"http://127.0.0.1:{Port}";

    private ServerProcess(string dataDir, string extra)
    {
        (DataDir, Port) = (dataDir, Interlocked.Increment(ref _port));
        Directory.CreateDirectory(dataDir);
        var conf = Path.Combine(dataDir, "test.conf");
        File.WriteAllText(conf, $"data_dir = {dataDir}\nserver = 127.0.0.1:{Port}\n{extra}");
        var dll = Path.Combine(AppContext.BaseDirectory, "rulego-server.dll");
        _process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!.EndsWith("dotnet", StringComparison.Ordinal) ? Environment.ProcessPath! : "dotnet", [dll, "-c", conf]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        _process.OutputDataReceived += (_, e) => { lock (Log) Log.AppendLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { lock (Log) Log.AppendLine(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = new(Base) };
    }

    public StringBuilder Log { get; } = new();

    public static async Task<ServerProcess> Start(string extra = "", string? dataDir = null)
    {
        var s = new ServerProcess(dataDir ?? Directory.CreateTempSubdirectory("rulego-srv").FullName, extra);
        for (var i = 0; i < 200; i++)
        {
            if (s._process.HasExited) throw new InvalidOperationException("server exited:\n" + s.Log);
            try { await s.Http.GetAsync("/"); return s; } catch (HttpRequestException) { await Task.Delay(50); }
        }
        throw new TimeoutException("server did not start:\n" + s.Log);
    }

    public async Task<(HttpStatusCode Code, string Body)> Send(string method, string url, string? body = null, string? token = null, string contentType = "application/json", string? origin = null)
    {
        using var m = new HttpRequestMessage(new(method), url);
        if (body is not null) m.Content = new StringContent(body, Encoding.UTF8, contentType);
        if (token is not null) m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null) m.Headers.Add("Origin", origin);
        using var r = await Http.SendAsync(m);
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    public async Task<Dict> Json(string method, string url, string? body = null, string? token = null)
    {
        var (code, text) = await Send(method, url, body, token);
        Assert.True(code == HttpStatusCode.OK, $"{method} {url}: {code} {text}\n{Log}");
        return Assert.IsType<Dict>(GoJson.Parse(text));
    }

    /// <summary>What Ctrl+C and `docker stop` do; returns the exit code.</summary>
    public async Task<int> Stop(TimeSpan limit)
    {
        using var kill = Process.Start("sh", ["-c", $"kill -TERM {_process.Id}"]);
        await _process.WaitForExitAsync().WaitAsync(limit);
        return _process.ExitCode;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        _process.Kill(true);
        await _process.WaitForExitAsync();
    }
}

public class ServerTests
{
    private const string Chain = """
{"ruleChain":{"id":"c1","name":"first chain","root":true,"debugMode":true,"additionalInfo":{"description":"doubles"}},"metadata":{"nodes":[
 {"id":"s1","type":"jsTransform","debugMode":true,"configuration":{"jsScript":"msg.v=msg.v*2; return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],"connections":[]}}
""";

    [Fact]
    public async Task RuleChain_Lifecycle()
    {
        await using var s = await ServerProcess.Start("save_run_log = true\n");
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1", Chain)).Code);
        var got = await s.Json("GET", "/api/v1/rules/c1");
        var info = (Dict)((Dict)got["ruleChain"]!)["additionalInfo"]!;
        Assert.Equal("admin", info["username"]);
        Assert.NotNull(info["createTime"]);
        Assert.Equal("c1", ((Dict)(await s.Json("GET", "/api/v1/rules/any/latest"))["ruleChain"]!)["id"]);
        var list = await s.Json("GET", "/api/v1/rules?keywords=first&page=1&size=10");
        Assert.Equal((1.0, 1), (list["total"], ((List<object?>)list["items"]!).Count));
        Assert.Equal(0.0, (await s.Json("GET", "/api/v1/rules?root=false"))["total"]);
        Assert.Empty((List<object?>)(await s.Json("GET", "/api/v1/rules?page=99"))["items"]!);

        Assert.Equal(42.0, (await s.Json("POST", "/api/v1/rules/c1/execute/T?debugMode=true", """{"v":21}"""))["v"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/notify/T", """{"v":1}""")).Code);
        var bad = await s.Send("POST", "/api/v1/rules/none/execute/T", "{}");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Code);
        Assert.Contains("rule chain not found", bad.Body);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        var debug = await s.Json("GET", "/api/v1/logs/debug?chainId=c1&nodeId=s1&page=1&size=10");
        Assert.True((double)debug["total"]! >= 4);
        var runs = await s.Json("GET", "/api/v1/logs/runs?chainId=c1");
        Assert.Equal(2.0, runs["total"]);
        var id = (string)((Dict)((List<object?>)runs["items"]!)[0]!)["id"]!;
        Assert.Equal(id, (await s.Json("GET", $"/api/v1/logs/runs?chainId=c1&id={id}"))["id"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("DELETE", $"/api/v1/logs/runs?chainId=c1&id={id}")).Code);
        Assert.Equal(1.0, (await s.Json("GET", "/api/v1/logs/runs?chainId=c1"))["total"]);

        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/operate/stop")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("POST", "/api/v1/rules/c1/execute/T", "{}")).Code);
        Assert.Equal(1.0, (await s.Json("GET", "/api/v1/rules?disabled=true"))["total"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/operate/start")).Code);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/operate/set-to-main")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("POST", "/api/v1/rules/c1/operate/bogus")).Code);

        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/base", """{"id":"c1","name":"renamed","root":true,"debugMode":false,"additionalInfo":{"description":"d"}}""")).Code);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1/config/vars", """{"k":"v"}""")).Code);
        var chain = (Dict)(await s.Json("GET", "/api/v1/rules/c1"))["ruleChain"]!;
        Assert.Equal("renamed", chain["name"]);
        Assert.Equal("v", ((Dict)((Dict)chain["configuration"]!)["vars"]!)["k"]);

        // A bad chain is stored with its error but reported as a failure.
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("POST", "/api/v1/rules/broken", """{"ruleChain":{"id":"broken"},"metadata":{"nodes":[{"id":"a","type":"nope"}]}}""")).Code);
        Assert.Contains("component not found", (string)((Dict)((Dict)(await s.Json("GET", "/api/v1/rules/broken"))["ruleChain"]!)["additionalInfo"]!)["message"]!);

        Assert.Equal(HttpStatusCode.OK, (await s.Send("DELETE", "/api/v1/rules/c1")).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Send("GET", "/api/v1/rules/c1")).Code);
    }

    [Fact]
    public async Task Chains_SurviveRestart()
    {
        var dir = Directory.CreateTempSubdirectory("rulego-srv").FullName;
        await using (var s = await ServerProcess.Start("", dir)) Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1", Chain)).Code);
        await using var again = await ServerProcess.Start("", dir);
        Assert.Equal(6.0, (await again.Json("POST", "/api/v1/rules/c1/execute/T", """{"v":3}"""))["v"]);
    }

    [Fact]
    public async Task Auth_Jwt_ApiKey_And_Isolation()
    {
        await using var s = await ServerProcess.Start("require_auth = true\n[users]\nadmin = pw1,key-admin-123456\nbob = pw2,key-bob-123456\n");
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("GET", "/api/v1/rules")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("GET", "/api/v1/rules", token: "garbage")).Code);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("POST", "/api/v1/login", """{"username":"admin","password":"wrong"}""")).Code);
        // The Go server accepts an unknown user with an empty password.
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("POST", "/api/v1/login", """{"username":"ghost","password":""}""")).Code);
        var token = (string)(await s.Json("POST", "/api/v1/login", """{"username":"admin","password":"pw1"}"""))["token"]!;
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1", Chain, token)).Code);
        Assert.Equal(1.0, (await s.Json("GET", "/api/v1/rules", token: "key-admin-123456"))["total"]);
        Assert.Equal(0.0, (await s.Json("GET", "/api/v1/rules", token: "key-bob-123456"))["total"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("POST", "/api/v1/mcp/wrong", "{}")).Code);
        // A token signed with the key published in rulego-server's sample config must not work.
        var forged = RuleGoAuthHandler.CreateToken(new ServerConfig { JwtSecretKey = "r6G7qZ8xk9P0y1Q2w3E4r5T6y7U8i9O0pL7z8x9CvBnM3k2l1" }, "admin").Token;
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("GET", "/api/v1/rules", token: forged)).Code);
    }

    [Fact]
    public async Task Security_CrossOrigin_And_PathTraversal()
    {
        await using var s = await ServerProcess.Start("cors_allow_origins = http://ui.example\n");
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Send("POST", "/api/v1/rules/c1", Chain, origin: "http://evil.example")).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Send("POST", "/api/v1/mcp/x", "{}", origin: "http://evil.example")).Code);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("GET", "/api/v1/rules", origin: "http://ui.example")).Code);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("GET", "/api/v1/rules", origin: s.Base)).Code);
        foreach (var bad in (string[])["..", "..%2F..%2Fx", "a%5Cb"])
            Assert.NotEqual(HttpStatusCode.OK, (await s.Send("POST", $"/api/v1/rules/{bad}", Chain)).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("GET", "/api/v1/locales?lang=..%2Fsecrets")).Code);
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("DELETE", "/api/v1/logs/runs")).Code);
        Assert.True(File.Exists(Path.Combine(s.DataDir, "secrets.json")));
    }

    [Fact]
    public async Task Components_Dynamic_Marketplace_Locale_SharedNodes()
    {
        await using var s = await ServerProcess.Start();
        var all = await s.Json("GET", "/api/v1/components");
        Assert.Contains(((List<object?>)all["nodes"]!).Cast<Dict>(), n => (string)n["type"]! == "jsFilter");
        Assert.Contains(((List<object?>)all["endpoints"]!).Cast<Dict>(), n => (string)n["type"]! == "endpoint/http");
        Assert.Contains("responseToBody", ((List<object?>)((Dict)((Dict)all["builtins"]!)["endpoints"]!)["outProcessors"]!).Cast<string>());
        const string comp = """{"ruleChain":{"id":"triple","name":"Triple","additionalInfo":{"version":"1.0","category":"math"}},"metadata":{"nodes":[{"id":"a","type":"jsTransform","configuration":{"jsScript":"msg.v=msg.v*${vars.factor}; return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],"connections":[]}}""";
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/dynamic-components/triple", comp)).Code);
        var form = ((List<object?>)(await s.Json("GET", "/api/v1/components"))["nodes"]!).Cast<Dict>().Single(n => (string)n["type"]! == "triple");
        Assert.Equal(("math", "dc"), (form["category"], form["componentKind"]));
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/use", """{"ruleChain":{"id":"use"},"metadata":{"nodes":[{"id":"n","type":"triple","configuration":{"factor":"3"}}],"connections":[]}}""")).Code);
        Assert.Equal(12.0, (await s.Json("POST", "/api/v1/rules/use/execute/T", """{"v":4}"""))["v"]);
        Assert.Equal(1.0, (await s.Json("GET", "/api/v1/dynamic-components"))["total"]);
        var market = await s.Json("GET", "/api/v1/marketplace/components?checkMy=true");
        Assert.Equal(true, ((Dict)((Dict)((Dict)((List<object?>)market["items"]!)[0]!)["ruleChain"]!)["additionalInfo"]!)["installed"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("DELETE", "/api/v1/dynamic-components/triple")).Code);
        Assert.Equal(0.0, (await s.Json("GET", "/api/v1/dynamic-components"))["total"]);

        Assert.Equal("{}", (await s.Send("GET", "/api/v1/locales")).Body);
        await s.Send("POST", "/api/v1/locales?lang=en", """{"a":"b"}""");
        Assert.Equal("b", (await s.Json("GET", "/api/v1/locales?lang=en"))["a"]);
        Assert.Contains("endpoint/http", (await s.Json("GET", "/api/v1/shared-nodes")).Keys);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/share-nodes/node", """{"id":"db1","name":"db","type":"dbClient","configuration":{}}""")).Code);
        Assert.Equal(1.0, (await s.Json("GET", "/api/v1/share-nodes/node"))["total"]);
        Assert.Equal("db1", (await s.Json("GET", "/api/v1/share-nodes/node/db1"))["id"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("DELETE", "/api/v1/share-nodes/node/db1")).Code);
    }

    [Fact]
    public async Task ChainRoute_OnSharedServer()
    {
        await using var s = await ServerProcess.Start();
        var dsl = """{"ruleChain":{"id":"web","root":true},"metadata":{"endpoints":[{"id":"e","type":"endpoint/http","configuration":{"server":"ref://SERVER"},"routers":[{"id":"r","params":["GET"],"from":{"path":"/hello/{name}"},"to":{"path":"web","wait":true,"processors":["responseToBody"]}}]}],"nodes":[{"id":"n","type":"jsTransform","configuration":{"jsScript":"msg='hi '+metadata.name; return {'msg':msg,'metadata':metadata,'msgType':msgType,'dataType':'TEXT'};"}}],"connections":[]}}"""
            .Replace("SERVER", $"127.0.0.1:{s.Port}");
        Assert.Equal((HttpStatusCode.OK, ""), await s.Send("POST", "/api/v1/rules/web", dsl));
        Assert.Equal("hi bob", (await s.Send("GET", "/hello/bob")).Body);
        await s.Send("POST", "/api/v1/rules/web/operate/stop");
        Assert.Equal(HttpStatusCode.NotFound, (await s.Send("GET", "/hello/bob")).Code);
    }

    [Fact]
    public async Task StaticUi_IsServed_WithoutTraversal()
    {
        var ui = Directory.CreateTempSubdirectory("rulego-ui").FullName;
        File.WriteAllText(Path.Combine(ui, "index.html"), "<h1>ui</h1>");
        await using var s = await ServerProcess.Start($"resource_mapping = /ui/*filepath={ui}\n");
        Assert.Equal((HttpStatusCode.OK, "<h1>ui</h1>"), await s.Send("GET", "/ui/"));
        Assert.Equal(HttpStatusCode.NotFound, (await s.Send("GET", "/ui/missing.js")).Code);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Send("GET", "/ui/..%2f..%2fetc%2fpasswd")).Code);
    }

    [Fact]
    public async Task DebugWebSocket()
    {
        await using var s = await ServerProcess.Start();
        await s.Send("POST", "/api/v1/rules/c1", Chain);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new($"ws://127.0.0.1:{s.Port}/api/v1/logs/ws/c1/client1"), CancellationToken.None);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await s.Send("POST", "/api/v1/rules/c1/execute/T", """{"v":1}""");
        var buf = new byte[65536];
        using var cts = new CancellationTokenSource(5000);
        var r = await ws.ReceiveAsync(buf, cts.Token);
        var evt = (Dict)GoJson.Parse(Encoding.UTF8.GetString(buf, 0, r.Count))!;
        Assert.Equal(("c1", "s1"), (evt["chainId"], evt["nodeId"]));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
    }

    /// <summary>What the UI's test panel does with login on: the run carries the token in a header, the log socket in its address.</summary>
    [Fact]
    public async Task DebugWebSocket_WithLogin()
    {
        await using var s = await ServerProcess.Start("require_auth = true\n[users]\nadmin = pw1\n");
        var token = (string)(await s.Json("POST", "/api/v1/login", """{"username":"admin","password":"pw1"}"""))["token"]!;
        Assert.Equal(HttpStatusCode.OK, (await s.Send("POST", "/api/v1/rules/c1", Chain, token)).Code);
        var url = $"ws://127.0.0.1:{s.Port}/api/v1/logs/ws/c1/client1";
        using var cts = new CancellationTokenSource(5000);
        using var refused = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => refused.ConnectAsync(new(url), cts.Token));
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new($"{url}?token={token}"), cts.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        const string run = "/api/v1/rules/c1/execute/T?debugMode=true&headersToMetadata=true";
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.Send("POST", run, """{"v":1}""")).Code);
        await s.Json("POST", run, """{"v":1}""", token);
        var buf = new byte[65536];
        var log = Encoding.UTF8.GetString(buf, 0, (await ws.ReceiveAsync(buf, cts.Token)).Count);
        Assert.Equal("s1", ((Dict)GoJson.Parse(log)!)["nodeId"]);
        Assert.DoesNotContain(token, log, StringComparison.Ordinal);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
    }

    /// <summary>An open test panel or MCP client must not hold up the shutdown.</summary>
    [Fact]
    public async Task OpenStreams_DoNotDelayShutdown()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no signal to ask a process to stop.");
        await using var s = await ServerProcess.Start();
        await s.Send("POST", "/api/v1/rules/c1", Chain);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new($"ws://127.0.0.1:{s.Port}/api/v1/logs/ws/c1/client1"), TestContext.Current.CancellationToken);
        using var sse = await s.Http.GetAsync("/api/v1/mcp/any/sse", HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, sse.StatusCode);
        Assert.Equal(0, await s.Stop(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Mcp_StreamableHttp_And_Sse()
    {
        await using var s = await ServerProcess.Start("[mcp]\nenable = true\nload_chains_as_tool = true\nload_components_as_tool = true\nload_apis_as_tool = true\n");
        await s.Send("POST", "/api/v1/rules/c1", Chain);
        Task<Dict> Rpc(string method, string args) => s.Json("POST", "/api/v1/mcp/any", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":" + args + "}");
        Assert.Equal("2025-06-18", ((Dict)(await Rpc("initialize", """{"protocolVersion":"2025-06-18"}"""))["result"]!)["protocolVersion"]);
        var tools = ((List<object?>)((Dict)(await Rpc("tools/list", "{}"))["result"]!)["tools"]!).Cast<Dict>().ToDictionary(t => (string)t["name"]!);
        Assert.Contains("executeRuleChain", tools.Keys);
        Assert.Contains("c1", tools.Keys);
        Assert.Contains("jsTransform", tools.Keys);
        Assert.DoesNotContain("jsFilter", tools.Keys); // excluded by *Filter
        Assert.DoesNotContain("for", tools.Keys);
        async Task<(string Text, bool Err)> Call(string name, string args)
        {
            var r = (Dict)(await Rpc("tools/call", "{\"name\":\"" + name + "\",\"arguments\":" + args + "}"))["result"]!;
            return ((string)((Dict)((List<object?>)r["content"]!)[0]!)["text"]!, r.ContainsKey("isError"));
        }
        Assert.Equal(("""{"v":10}""", false), await Call("executeRuleChain", """{"id":"c1","inMessage":{"v":5}}"""));
        Assert.Equal(("""{"v":4}""", false), await Call("c1", """{"v":2}"""));
        Assert.Equal(("""{"x":1}""", false), await Call("jsTransform", """{"jsScript":"msg.x=1; return {'msg':msg,'metadata':metadata,'msgType':msgType};","inMessage":{}}"""));
        Assert.True((await Call("executeRuleChain", """{"id":"nope","inMessage":{}}""")).Err);
        Assert.Equal(("delete ok", false), await Call("deleteRuleChain", """{"id":"c1"}"""));
        Assert.True((await Rpc("tools/call", """{"name":"c1"}""")).ContainsKey("error"));

        using var resp = await s.Http.GetAsync("/api/v1/mcp/any/sse", HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        Assert.Equal("event: endpoint", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        var path = (await reader.ReadLineAsync(TestContext.Current.CancellationToken))!["data: ".Length..];
        Assert.Equal(HttpStatusCode.Accepted, (await s.Send("POST", path, """{"jsonrpc":"2.0","id":7,"method":"ping"}""")).Code);
        await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        Assert.Equal("event: message", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Contains("\"id\":7", await reader.ReadLineAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Send("POST", "/api/v1/mcp/any/message?sessionId=bad", "{}")).Code);
    }
}

public class WorkspaceManagerTests
{
    [Fact]
    public void Dispose_StopsEveryCreatedWorkspacesEngines()
    {
        var config = new RuleGo.Server.ServerConfig { DataDir = Directory.CreateTempSubdirectory("rulego-ws").FullName };
        var spaces = new RuleGo.Server.WorkspaceManager(config, new StdLogger(TextWriter.Null), new RuleGo.Engine.NodePool());
        var ws = spaces.Get(config.DefaultUsername)!;
        ws.SaveAndLoad("c1", """{"ruleChain":{"id":"c1","name":"c1"},"metadata":{"nodes":[{"id":"s1","type":"jsTransform","configuration":{"jsScript":"return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],"connections":[]}}""");
        Assert.NotNull(ws.Pool.Get("c1"));
        spaces.Dispose();
        Assert.Null(ws.Pool.Get("c1"));
    }
}

public class MarketplaceTests
{
    private const string Chain = """
{"ruleChain":{"id":"shared1","name":"shared chain","root":true},"metadata":{"nodes":[{"id":"s1","type":"jsTransform","configuration":{"jsScript":"return {'msg':msg,'metadata':metadata,'msgType':msgType};"}}],"connections":[]}}
""";

    [Fact]
    public async Task ConfiguredMarketplace_IsProxied_WithQuery()
    {
        await using var market = await ServerProcess.Start();
        Assert.Equal(HttpStatusCode.OK, (await market.Send("POST", "/api/v1/rules/shared1", Chain)).Code);
        await using var s = await ServerProcess.Start($"marketplace_base_url = {market.Base}/api/v1\n");
        var chains = await s.Json("GET", "/api/v1/marketplace/chains?keywords=shared&root=true&page=1&size=5");
        Assert.Equal(1.0, chains["total"]);
        Assert.Equal("shared1", ((Dict)((Dict)((List<object?>)chains["items"]!)[0]!)["ruleChain"]!)["id"]);
        Assert.Equal(0.0, (await s.Json("GET", "/api/v1/marketplace/chains?keywords=nothing"))["total"]);
        Assert.Equal(HttpStatusCode.OK, (await s.Send("GET", "/api/v1/marketplace/components")).Code);
    }

    [Fact]
    public async Task UnreachableMarketplace_IsAnError()
    {
        await using var s = await ServerProcess.Start("marketplace_base_url = http://127.0.0.1:1\n");
        var (code, body) = await s.Send("GET", "/api/v1/marketplace/chains");
        Assert.NotEqual(HttpStatusCode.OK, code);
        Assert.Contains("marketplace:", body);
    }
}

public class ServerConfigTests
{
    private static ServerConfig Load(string ini, Dictionary<string, string>? env = null)
    {
        var f = Path.GetTempFileName();
        File.WriteAllText(f, ini);
        return ServerConfig.Load(f, k => env?.GetValueOrDefault(k));
    }

    [Fact]
    public void Ini_Env_Precedence()
    {
        var c = Load("server = :1\ndebug = true\nmax_node_log_size=7\n[mcp]\nenable=false\n[global]\na = b=c\n[users]\nu = p,k\n", new() { ["RULEGO_SERVER"] = ":2" });
        Assert.Equal((":2", true, 7, false, "b=c"), (c.Server, c.Debug, c.MaxNodeLogSize, c.Mcp.Enable, c.Global["a"]));
        Assert.True(c.CheckPassword("u", "p"));
        Assert.False(c.CheckPassword("u", ""));
        Assert.False(c.CheckPassword("nobody", ""));
        Assert.Equal(("u", null), (c.GetUsernameByApiKey("k"), c.GetUsernameByApiKey("")));
    }

    [Fact]
    public void GeneratedSecrets_Persist_And_PublicOnesAreReplaced()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        ServerConfig New()
        {
            var c = Load($"data_dir = {dir}\njwt_secret_key = r6G7qZ8xk9P0y1Q2w3E4r5T6y7U8i9O0pL7z8x9CvBnM3k2l1\n");
            c.EnsureSecrets(new ServerLogger(Path.Combine(dir, "log")));
            return c;
        }
        var (a, b) = (New(), New());
        Assert.NotEqual("r6G7qZ8xk9P0y1Q2w3E4r5T6y7U8i9O0pL7z8x9CvBnM3k2l1", a.JwtSecretKey);
        Assert.Equal((a.JwtSecretKey, a.Users["admin"]), (b.JwtSecretKey, b.Users["admin"]));
        Assert.True(a.CheckPassword("admin", a.Users["admin"].Password));
    }

    [Theory, InlineData("a", true), InlineData("中文-1.2", true), InlineData("..", false), InlineData("a/b", false), InlineData("a\\b", false), InlineData("", false), InlineData("a\0", false)]
    public void Names_Valid(string name, bool ok) => Assert.Equal(ok, Names.IsValid(name));
}
