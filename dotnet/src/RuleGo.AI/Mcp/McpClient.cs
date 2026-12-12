using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
namespace RuleGo.AI.Mcp;

/// <summary>A tool a server offers.</summary>
public sealed record McpToolInfo(string Name, string Description, JsonObject? InputSchema);

/// <summary>A tools/call result: content items as sent (text, image, resource...), the error flag and any structured content.</summary>
public sealed record McpCallResult(List<JsonObject> Content, bool IsError, JsonNode? StructuredContent);

public sealed class McpException(string message, Exception? inner = null) : RuleGoException(message, inner);

/// <summary>Moves JSON-RPC messages to a server and back.</summary>
public interface IMcpTransport : IAsyncDisposable
{
    Task<JsonObject> RequestAsync(JsonObject request, CancellationToken ct);
    Task NotifyAsync(JsonObject notification, CancellationToken ct);
}

/// <summary>
/// A Model Context Protocol client over streamable HTTP (an http(s) URL) or stdio (a command line), as mark3labs/mcp-go is used by the
/// Go module: initialize, tools/list, tools/call.
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    public const string ProtocolVersion = "2025-11-25";
    private readonly IMcpTransport _transport;
    private long _nextId;

    public McpClient(IMcpTransport transport) => _transport = transport;

    /// <summary>A client for the server address; not yet initialized.</summary>
    public static McpClient Create(string server, HttpClient? http = null)
    {
        if (server.StartsWith("http://", StringComparison.Ordinal) || server.StartsWith("https://", StringComparison.Ordinal))
            return new McpClient(new StreamableHttpTransport(server, http));
        var args = ParseCommand(server);
        if (args.Count == 0) throw new McpException($"无效的 MCP 命令: {server}");
        try { return new McpClient(StdioTransport.Start(args[0], args.Skip(1))); }
        catch (Exception e) when (e is not McpException) { throw new McpException($"启动 MCP 客户端失败: {e.Message}", e); }
    }

    /// <summary>Creates and initializes a client; errors carry the Go texts.</summary>
    public static async Task<McpClient> ConnectAsync(string server, string clientName, string clientVersion, CancellationToken ct = default)
    {
        var c = Create(server);
        try
        {
            await c.InitializeAsync(clientName, clientVersion, ct).ConfigureAwait(false);
            return c;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw new McpException($"初始化 MCP 客户端失败: {e.Message}", e);
        }
    }

    /// <summary>Splits a command line on spaces outside single or double quotes; quotes are removed (Go mcp.ParseCommand).</summary>
    public static List<string> ParseCommand(string cmd)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        foreach (var r in cmd)
        {
            if (r == ' ' && quote == '\0')
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
            }
            else if (r is '"' or '\'')
            {
                if (quote == r) quote = '\0';
                else if (quote == '\0') quote = r;
                else current.Append(r);
            }
            else current.Append(r);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private async Task<JsonObject> CallAsync(string method, JsonObject? @params, CancellationToken ct)
    {
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _nextId), ["method"] = method };
        if (@params is not null) req["params"] = @params;
        var resp = await _transport.RequestAsync(req, ct).ConfigureAwait(false);
        if (resp["error"] is JsonObject err) throw new McpException(err["message"]?.GetValue<string>() ?? "unknown error");
        return resp["result"] as JsonObject ?? [];
    }

    public async Task InitializeAsync(string clientName, string clientVersion, CancellationToken ct = default)
    {
        await CallAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = clientName, ["version"] = clientVersion },
        }, ct).ConfigureAwait(false);
        if (_transport is StreamableHttpTransport h) h.ProtocolVersion = ProtocolVersion;
        await _transport.NotifyAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct).ConfigureAwait(false);
    }

    public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct = default)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        do
        {
            var result = await CallAsync("tools/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, ct).ConfigureAwait(false);
            foreach (var t in result["tools"] as JsonArray ?? [])
                if (t is JsonObject o)
                    tools.Add(new(o["name"]?.GetValue<string>() ?? "", o["description"]?.GetValue<string>() ?? "", o["inputSchema"]?.DeepClone() as JsonObject));
            cursor = result["nextCursor"]?.GetValue<string>();
        } while (!string.IsNullOrEmpty(cursor));
        return tools;
    }

    public async Task<McpCallResult> CallToolAsync(string name, Dict arguments, CancellationToken ct = default)
    {
        var args = JsonNode.Parse(GoJson.Serialize(arguments)) as JsonObject ?? [];
        var result = await CallAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args }, ct).ConfigureAwait(false);
        var content = (result["content"] as JsonArray ?? []).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
        return new(content, result["isError"]?.GetValueKind() == JsonValueKind.True, result["structuredContent"]?.DeepClone());
    }

    /// <summary>
    /// The text the Go tools return for a result: text items as they are, images via <paramref name="describeImage"/> (else as JSON), other
    /// items as JSON, one per line; with <paramref name="structured"/>, "structured:" and the structured content (8 KiB at most).
    /// An error result throws "MCP 工具错误: …".
    /// </summary>
    public static string FormatResult(McpCallResult r, Func<string, string, string>? describeImage = null, bool structured = false)
    {
        if (r.IsError)
            throw new McpException(r.Content.FirstOrDefault() is { } first && first["type"]?.GetValue<string>() == "text"
                ? $"MCP 工具错误: {first["text"]?.GetValue<string>()}" : "MCP 工具错误: 未知错误");
        var lines = new List<string>();
        foreach (var c in r.Content)
        {
            var type = c["type"]?.GetValue<string>();
            if (type == "text") lines.Add(c["text"]?.GetValue<string>() ?? "");
            else if (type == "image" && describeImage is not null) lines.Add(describeImage(c["mimeType"]?.GetValue<string>() ?? "", c["data"]?.GetValue<string>() ?? ""));
            else lines.Add(c.ToJsonString());
        }
        if (structured && r.StructuredContent is { } sc)
        {
            var s = GoJson.Serialize(GoJson.Parse(sc.ToJsonString()));
            const int max = 8 << 10;
            if (Encoding.UTF8.GetByteCount(s) > max) s = Tools.Common.Utf8Text.Prefix(s, max) + "…(truncated)";
            lines.Add("structured:");
            lines.Add(s);
        }
        return string.Join('\n', lines);
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}

/// <summary>Streamable HTTP: each message is POSTed; the reply is JSON or an SSE stream holding it. Keeps the server's session id.</summary>
public sealed class StreamableHttpTransport(string url, HttpClient? http = null) : IMcpTransport
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http = http ?? SharedHttp;
    private string? _sessionId;
    public string ProtocolVersion { get; set; } = "";

    private HttpRequestMessage Build(HttpMethod method, JsonObject? body)
    {
        var req = new HttpRequestMessage(method, new Uri(url));
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_sessionId is not null) req.Headers.Add("Mcp-Session-Id", _sessionId);
        if (ProtocolVersion.Length > 0) req.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        return req;
    }

    private async Task<HttpResponseMessage> SendAsync(JsonObject body, CancellationToken ct)
    {
        using var req = Build(HttpMethod.Post, body);
        var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.Headers.TryGetValues("Mcp-Session-Id", out var ids)) _sessionId = ids.FirstOrDefault() ?? _sessionId;
        if (resp.IsSuccessStatusCode) return resp;
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound && _sessionId is not null) throw new McpException("session terminated (404). need to re-initialize");
            throw new McpException($"request failed with status {(int)resp.StatusCode}: {text}");
        }
    }

    public async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken ct)
    {
        var id = request["id"]!.ToJsonString();
        using var resp = await SendAsync(request, ct).ConfigureAwait(false);
        if (resp.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), Encoding.UTF8);
            var data = new StringBuilder();
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Append(line.AsSpan(5).TrimStart(' ')).Append('\n'); continue; }
                if (line.Length > 0 || data.Length == 0) continue;
                if (Match(data.ToString(), id) is { } m) return m;
                data.Clear();
            }
            if (data.Length > 0 && Match(data.ToString(), id) is { } last) return last;
            throw new McpException("unexpected end of event stream");
        }
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var node = JsonNode.Parse(text);
        if (node is JsonArray arr) node = arr.OfType<JsonObject>().FirstOrDefault(o => o["id"]?.ToJsonString() == id);
        return node as JsonObject ?? throw new McpException("invalid response");
    }

    private static JsonObject? Match(string data, string id)
    {
        try { return JsonNode.Parse(data) is JsonObject o && o["id"]?.ToJsonString() == id && (o.ContainsKey("result") || o.ContainsKey("error")) ? o : null; }
        catch (JsonException) { return null; }
    }

    public async Task NotifyAsync(JsonObject notification, CancellationToken ct)
    {
        using var _ = await SendAsync(notification, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_sessionId is null) return;
        try
        {
            using var req = Build(HttpMethod.Delete, null);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
        _sessionId = null;
    }
}

/// <summary>stdio: a child process speaking newline-delimited JSON-RPC on stdin/stdout. Pings from the server are answered.</summary>
public sealed class StdioTransport : IMcpTransport
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Task _reader;

    private StdioTransport(Process p)
    {
        _process = p;
        _reader = Task.Run(ReadLoopAsync);
        _ = Task.Run(async () =>
        {
            try { while (await p.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
    }

    public static StdioTransport Start(string command, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return new StdioTransport(Process.Start(psi) ?? throw new McpException($"failed to start {command}"));
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                JsonObject? msg;
                try { msg = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (msg is null) continue;
                var id = msg["id"]?.ToJsonString();
                if (msg.ContainsKey("method"))
                {
                    if (id is null) continue;
                    var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = msg["id"]!.DeepClone() };
                    if (msg["method"]?.GetValue<string>() == "ping") reply["result"] = new JsonObject();
                    else reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" };
                    await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false);
                }
                else if (id is not null && _pending.TryRemove(id, out var tcs)) tcs.TrySetResult(msg);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        foreach (var (k, tcs) in _pending)
            if (_pending.TryRemove(k, out _)) tcs.TrySetException(new McpException("transport closed"));
    }

    private async Task WriteAsync(JsonObject msg, CancellationToken ct)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(msg.ToJsonString().AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { throw new McpException($"transport closed: {e.Message}", e); }
        finally { _write.Release(); }
    }

    public async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken ct)
    {
        var id = request["id"]!.ToJsonString();
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            if (_reader.IsCompleted) throw new McpException("transport closed");
            await WriteAsync(request, ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(JsonObject notification, CancellationToken ct) => WriteAsync(notification, ct);

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); }
        catch (IOException) { }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _process.Kill(entireProcessTree: true); }
        _process.Dispose();
        _write.Dispose();
    }
}
