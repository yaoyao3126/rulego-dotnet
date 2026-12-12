using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
namespace RuleGo.AI.Endpoints;

/// <summary>A tool the server offers: its JSON description and its handler, which returns a CallToolResult object.</summary>
public sealed record McpServerTool(JsonObject Tool, Func<Context, Dict?, Task<JsonObject>> Handler);

/// <summary>JSON-RPC error codes.</summary>
public static class JsonRpcCodes
{
    public const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, InternalError = -32603;
}

/// <summary>The MCP methods a tools-only server answers, as mark3labs/mcp-go's MCPServer does: initialize, ping, tools/list, tools/call.</summary>
public sealed class McpToolServer(string name, string version, ILogger? logger = null)
{
    public static readonly string[] ProtocolVersions = [Mcp.McpClient.ProtocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly ConcurrentDictionary<string, McpServerTool> _tools = new();
    public string Name => name;
    public string Version => version;

    public void AddTool(JsonObject tool, Func<Context, Dict?, Task<JsonObject>> handler) =>
        _tools[tool["name"]?.GetValue<string>() ?? ""] = new(tool, handler);

    public void DeleteTools(params string[] names) { foreach (var n in names) _tools.TryRemove(n, out _); }
    public IReadOnlyCollection<string> ToolNames => [.. _tools.Keys];

    /// <summary>A tool with an object schema (mcp-go NewTool): string properties, required, and the default annotations.</summary>
    public static JsonObject NewTool(string name, string description, JsonObject properties, IEnumerable<string>? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required?.ToList() is { Count: > 0 } r) schema["required"] = new JsonArray([.. r.Select(x => (JsonNode)x)]);
        var tool = new JsonObject { ["name"] = name };
        if (description.Length > 0) tool["description"] = description;
        tool["inputSchema"] = schema;
        tool["annotations"] = new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = true, ["idempotentHint"] = false, ["openWorldHint"] = true };
        return tool;
    }

    /// <summary>A tool with a schema as given (mcp-go NewToolWithRawSchema).</summary>
    public static JsonObject NewToolWithRawSchema(string name, string description, JsonNode schema)
    {
        var tool = new JsonObject { ["name"] = name };
        if (description.Length > 0) tool["description"] = description;
        tool["inputSchema"] = schema.DeepClone();
        tool["annotations"] = new JsonObject();
        return tool;
    }

    public static JsonObject TextResult(string text, bool isError = false)
    {
        var r = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        if (isError) r["isError"] = true;
        return r;
    }

    public static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static JsonObject Result(JsonNode? id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    /// <summary>The reply to one message; null for notifications and responses.</summary>
    public async Task<JsonObject?> HandleAsync(Context ctx, JsonNode? message)
    {
        if (message is not JsonObject m) return Error(null, JsonRpcCodes.ParseError, "Failed to parse message");
        var id = m["id"];
        if (m["jsonrpc"]?.GetValueKind() != JsonValueKind.String || m["jsonrpc"]!.GetValue<string>() != "2.0")
            return Error(id, JsonRpcCodes.InvalidRequest, "Invalid JSON-RPC version");
        if (m["method"]?.GetValueKind() != JsonValueKind.String) return null;
        if (id is null) return null;
        var method = m["method"]!.GetValue<string>();
        var p = m["params"] as JsonObject;
        try
        {
            return method switch
            {
                "initialize" => Result(id, Initialize(p)),
                "ping" => Result(id, []),
                "tools/list" => Result(id, ListTools()),
                "tools/call" => await CallToolAsync(ctx, id, p).ConfigureAwait(false),
                _ => Error(id, JsonRpcCodes.MethodNotFound, $"Method {method} not found"),
            };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone)
        {
            return Error(id, JsonRpcCodes.InternalError, e.Message);
        }
    }

    private JsonObject Initialize(JsonObject? p)
    {
        var requested = p?["protocolVersion"]?.GetValueKind() == JsonValueKind.String ? p["protocolVersion"]!.GetValue<string>() : "";
        var caps = new JsonObject();
        if (!_tools.IsEmpty) caps["tools"] = new JsonObject { ["listChanged"] = true };
        return new()
        {
            ["protocolVersion"] = ProtocolVersions.Contains(requested) ? requested : Mcp.McpClient.ProtocolVersion,
            ["capabilities"] = caps,
            ["serverInfo"] = new JsonObject { ["name"] = name, ["version"] = version },
        };
    }

    private JsonObject ListTools() =>
        new() { ["tools"] = new JsonArray([.. _tools.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (JsonNode)t.Value.Tool.DeepClone())]) };

    private async Task<JsonObject> CallToolAsync(Context ctx, JsonNode id, JsonObject? p)
    {
        var toolName = p?["name"]?.GetValueKind() == JsonValueKind.String ? p["name"]!.GetValue<string>() : "";
        if (!_tools.TryGetValue(toolName, out var tool)) return Error(id, JsonRpcCodes.InvalidParams, $"tool '{toolName}' not found: tool not found");
        var args = p?["arguments"] is JsonObject a ? GoJson.Parse(a.ToJsonString()) as Dict : null;
        try { return Result(id, await tool.Handler(ctx, args).ConfigureAwait(false)); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone)
        {
            logger?.Debug($"mcp tool {toolName} failed: {e.Message}");
            return Error(id, JsonRpcCodes.InternalError, e.Message);
        }
    }
}

/// <summary>
/// The MCP SSE transport (mcp-go SSEServer): GET {base}/sse holds an event stream that first names the message endpoint;
/// POST {base}/message?sessionId=… is answered 202 and its reply goes down that stream.
/// </summary>
public sealed class McpSseServer(McpToolServer server, string basePath, ILogger? logger = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, Channel<string>> _sessions = new();
    private CancellationTokenSource _shutdown = new();
    public McpToolServer Server => server;
    public string SsePath { get; } = NormalizePath(basePath, "/sse");
    public string MessagePath { get; } = NormalizePath(basePath, "/message");
    public int SessionCount => _sessions.Count;

    /// <summary>The joined path with one leading slash and no doubled or trailing slashes (Go path.Join).</summary>
    public static string NormalizePath(params string[] parts) =>
        "/" + string.Join('/', parts.SelectMany(p => p.Split('/', StringSplitOptions.RemoveEmptyEntries)));

    public Task ServeAsync(HttpContext http)
    {
        var path = http.Request.Path.Value ?? "";
        if (path == SsePath) return HandleSseAsync(http);
        if (path == MessagePath) return HandleMessageAsync(http);
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return http.Response.WriteAsync("404 page not found\n");
    }

    public async Task HandleSseAsync(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            await http.Response.WriteAsync("Method not allowed\n").ConfigureAwait(false);
            return;
        }
        var r = http.Response;
        r.Headers.ContentType = "text/event-stream";
        r.Headers.CacheControl = "no-cache";
        r.Headers.Connection = "keep-alive";
        r.Headers.AccessControlAllowOrigin = "*";
        var id = Guid.NewGuid().ToString();
        var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(100) { SingleReader = true });
        _sessions[id] = queue;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, _shutdown.Token);
        try
        {
            await r.WriteAsync($"event: endpoint\ndata: {MessagePath}?sessionId={id}\r\n\r\n", life.Token).ConfigureAwait(false);
            await r.Body.FlushAsync(life.Token).ConfigureAwait(false);
            await foreach (var ev in queue.Reader.ReadAllAsync(life.Token).ConfigureAwait(false))
            {
                await r.WriteAsync(ev, life.Token).ConfigureAwait(false);
                await r.Body.FlushAsync(life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
        finally { _sessions.TryRemove(id, out _); }
    }

    private static async Task WriteErrorAsync(HttpResponse r, int code, string message)
    {
        r.StatusCode = StatusCodes.Status400BadRequest;
        r.ContentType = "application/json";
        await r.WriteAsync(McpToolServer.Error(null, code, message).ToJsonString() + "\n").ConfigureAwait(false);
    }

    public async Task HandleMessageAsync(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method)) { await WriteErrorAsync(http.Response, JsonRpcCodes.InvalidRequest, "Method not allowed").ConfigureAwait(false); return; }
        var id = http.Request.Query["sessionId"].ToString();
        if (id.Length == 0) { await WriteErrorAsync(http.Response, JsonRpcCodes.InvalidParams, "Missing sessionId").ConfigureAwait(false); return; }
        if (!_sessions.TryGetValue(id, out var queue)) { await WriteErrorAsync(http.Response, JsonRpcCodes.InvalidParams, "Invalid session ID").ConfigureAwait(false); return; }
        JsonNode? message;
        try { message = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false); }
        catch (JsonException) { await WriteErrorAsync(http.Response, JsonRpcCodes.ParseError, "Parse error").ConfigureAwait(false); return; }
        http.Response.StatusCode = StatusCodes.Status202Accepted;
        _ = Task.Run(async () =>
        {
            var reply = await server.HandleAsync(Context.Background, message).ConfigureAwait(false);
            if (reply is null) return;
            if (!queue.Writer.TryWrite($"event: message\ndata: {reply.ToJsonString()}\n\n")) logger?.Warn($"Event queue full for session {id}");
        });
    }

    /// <summary>Ends every open stream.</summary>
    public void Shutdown()
    {
        var old = Interlocked.Exchange(ref _shutdown, new CancellationTokenSource());
        old.Cancel();
        old.Dispose();
        foreach (var (_, q) in _sessions) q.Writer.TryComplete();
        _sessions.Clear();
    }

    public void Dispose()
    {
        Shutdown();
        _shutdown.Dispose();
    }
}

/// <summary>SSE servers by chain id, so chains sharing a server and its default route each answer for their own tools.</summary>
public sealed class McpSseServerPool
{
    private readonly ConcurrentDictionary<string, McpSseServer> _cache = new();
    public static McpSseServerPool Default { get; } = new();
    public McpSseServer? Get(string id) => _cache.GetValueOrDefault(id);
    public void Add(string id, McpSseServer server) => _cache[id] = server;
    public void Delete(string id) => _cache.TryRemove(id, out _);
}
