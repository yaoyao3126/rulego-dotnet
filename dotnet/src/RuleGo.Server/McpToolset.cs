using System.IO.Enumeration;
using System.Threading.Channels;
namespace RuleGo.Server;

public sealed record McpTool(string Name, string Description, object? InputSchema, [property: JsonSkip] Func<Dict, Context, Task<string>> Call);

/// <summary>Exposes a workspace's components, chains and management operations as MCP tools, over SSE or streamable HTTP.</summary>
public sealed class McpToolset(McpConfig config, Workspace workspace)
{
    private static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly ConcurrentDictionary<string, McpTool> _tools = new();
    private readonly ConcurrentDictionary<string, Channel<string>> _sessions = new();

    public Callbacks Callbacks() => new()
    {
        OnNew = (id, dsl) => AddChain(id, dsl),
        OnUpdated = (chainId, nodeId, dsl) => AddChain(chainId, dsl),
        OnDeleted = Remove,
    };

    public void LoadTools()
    {
        if (config.LoadComponentsAsTool)
            foreach (var (name, form) in workspace.RuleConfig.ComponentsRegistry!.GetComponentForms())
                if (!Excluded(name, config.ExcludeComponents)) AddComponent(name, form);
        if (config.LoadApisAsTool) AddApiTools();
    }

    private static bool Excluded(string name, string patterns) =>
        patterns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: false));

    public void Remove(string name) { _tools.TryRemove(name, out _); NotifyListChanged(); }

    private void Add(McpTool t) { _tools[t.Name] = t; NotifyListChanged(); }

    private static Dict Schema(IEnumerable<(string Name, string Type, string Desc, bool Required)> fields)
    {
        var list = fields.ToList();
        var schema = new Dict
        {
            ["type"] = "object",
            ["properties"] = list.ToDictionary(f => f.Name, f =>
            {
                var d = new Dict { ["type"] = f.Type, ["description"] = f.Desc };
                if (f.Type == "array") d["items"] = new Dict();
                return (object?)d;
            }),
        };
        if (list.Exists(f => f.Required)) schema["required"] = list.Where(f => f.Required).Select(f => f.Name).ToList();
        return schema;
    }

    /// <summary>A component as a tool: its form fields are the arguments, and a call runs one message through a fresh node.</summary>
    public void AddComponent(string name, ComponentForm form) => Add(new(name, form.Desc.Length > 0 ? form.Desc : name,
        Schema((form.Fields ?? []).Select(f => (f.Name, JsonSchemaType(f.Type), f.Desc.Length > 0 ? f.Desc : f.Name, f.Required))),
        (args, ctx) => RunComponentAsync(name, args, ctx)));

    private static readonly Dictionary<string, string> SchemaTypes = new(StringComparer.Ordinal)
    {
        ["array"] = "array", ["slice"] = "array",
        ["map"] = "object", ["object"] = "object", ["struct"] = "object",
        ["bool"] = "boolean", ["boolean"] = "boolean",
    };

    /// <summary>The JSON Schema type for a form field's Go type; ints and floats are numbers, anything else a string.</summary>
    internal static string JsonSchemaType(string goType)
    {
        if (SchemaTypes.TryGetValue(goType, out var t)) return t;
        return goType.StartsWith("int", StringComparison.Ordinal) || goType.StartsWith("float", StringComparison.Ordinal) ? "number" : "string";
    }

    /// <summary>Initializes the component with the arguments, sends it "inMessage", and returns the data it ends with.</summary>
    private async Task<string> RunComponentAsync(string name, Dict args, Context ctx)
    {
        var node = workspace.RuleConfig.ComponentsRegistry!.NewNode(name);
        node.Init(workspace.RuleConfig, new Configuration(args));
        try
        {
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var rc = new DefaultRuleContext(ctx, workspace.RuleConfig, null, null, null, workspace.RuleConfig.Pool, (_, m, err, _) =>
            {
                if (err is not null) done.TrySetException(err); else done.TrySetResult(m.GetData());
            }, workspace.Pool);
            var msg = RuleMsg.FromJson(Str.ToString(args.GetValueOrDefault("inMessage")));
            rc.AsTerminal(msg);
            await node.OnMsgAsync(rc, msg).ConfigureAwait(false);
            return await done.Task.WaitAsync(ctx.Token).ConfigureAwait(false);
        }
        finally { node.Destroy(); }
    }

    private void AddChain(string id, string dsl)
    {
        if (Excluded(id, config.ExcludeChains)) return;
        RuleChain def;
        try { def = GoJson.Deserialize<RuleChain>(dsl); } catch (RuleGoException) { return; }
        var desc = Str.ToString(def.Info.GetAdditionalInfo("description")) is { Length: > 0 } d ? d : def.Info.Name;
        if (desc.Length == 0) return;
        var vars = DslUtil.ParseVars(Keys.Msg, def);
        var schema = def.Info.GetAdditionalInfo("inputSchema")
            ?? (vars.Count > 0 ? Schema(vars.Select(v => (v, "string", "input param: " + v, true))) : Schema([("inMessage", "object", "input message", false)]));
        Add(new(id, desc, schema, (args, ctx) => Execute(id, args.TryGetValue("inMessage", out var m) ? Str.ToString(m) : GoJson.Serialize(args), ctx)));
    }

    private async Task<string> Execute(string chainId, string data, Context ctx)
    {
        var engine = workspace.Pool.Get(chainId) ?? throw new RuleGoException("rule chain not found");
        var result = ""; Exception? error = null;
        await engine.OnMsgAndWaitAsync(RuleMsg.FromJson(data), Options.WithContext(ctx), Options.OnEnd((_, m, err, _) => (result, error) = (m.GetData(), err))).ConfigureAwait(false);
        return error is null ? result : throw error;
    }

    private void AddApiTools()
    {
        static string S(Dict a, string k) => Str.ToString(a.GetValueOrDefault(k)).Trim();
        static bool? B(Dict a, string k) => Cast.TryToBool(a.GetValueOrDefault(k), out var b) ? b : null;
        static int I(Dict a, string k, int dflt) => Cast.TryToInt64(a.GetValueOrDefault(k), out var n) ? (int)n : dflt;
        static string Need(Dict a, string k) => S(a, k) is { Length: > 0 } v ? v : throw new RuleGoException($"{k} is required");
        Add(new("listRuleChain", "ListNode RuleGo rule chain", Schema([("keywords", "string", "Keywords for filtering rule chains", false), ("root", "boolean", "Indicates whether the rule chain is a root rule chain", false),
            ("disabled", "boolean", "Indicates whether the rule chain is disabled", false), ("page", "number", "Page number for pagination", false), ("size", "number", "Number of items per page for pagination", false)]),
            (a, _) => Task.FromResult(GoJson.Serialize(workspace.Rules.List(S(a, "keywords"), B(a, "root"), B(a, "disabled"), I(a, "size", 20), I(a, "page", 1)).ToDict()))));
        Add(new("saveRuleChain", "Save or update RuleGo rule chain", Schema([("id", "string", "rule chain id", true), ("body", "object", "rule chain", true)]), (a, _) =>
        {
            workspace.SaveAndLoad(Need(a, "id"), a.TryGetValue("body", out var b) ? b as string ?? GoJson.Serialize(b) : throw new RuleGoException("body is required"));
            return Task.FromResult("save ok");
        }));
        Add(new("deleteRuleChain", "Delete RuleGo rule chain", Schema([("id", "string", "rule chain id", true)]), (a, _) => { workspace.Delete(Need(a, "id")); return Task.FromResult("delete ok"); }));
        Add(new("executeRuleChain", "Execute RuleGo rule chain by chain id", Schema([("id", "string", "Rule chain id", true), ("inMessage", "object", "Execute rule chain input message", true)]),
            (a, ctx) => Execute(Need(a, "id"), S(a, "inMessage"), ctx)));
    }

    /// <summary>Handles one JSON-RPC message; null for notifications.</summary>
    public async Task<string?> HandleAsync(string json, CancellationToken ct)
    {
        if (!GoJson.TryParse(json, out var parsed) || parsed is not Dict req) return Reply(null, error: (-32700, "Parse error"));
        if (!req.TryGetValue("id", out var id)) return null;
        var args = req.GetValueOrDefault("params") as Dict ?? [];
        return req.GetValueOrDefault("method") switch
        {
            "initialize" => Reply(id, Initialize(args)),
            "ping" => Reply(id, new Dict()),
            "tools/list" => Reply(id, new Dict { ["tools"] = _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList() }),
            "tools/call" => await CallToolAsync(id, args, ct).ConfigureAwait(false),
            _ => Reply(id, error: (-32601, "Method not found")),
        };
    }

    /// <summary>Agrees on the client's protocol version when supported, else offers the newest.</summary>
    private static Dict Initialize(Dict args)
    {
        var v = Str.ToString(args.GetValueOrDefault("protocolVersion"));
        return new Dict
        {
            ["protocolVersion"] = SupportedVersions.Contains(v) ? v : SupportedVersions[0],
            ["capabilities"] = new Dict { ["tools"] = new Dict { ["listChanged"] = true } },
            ["serverInfo"] = new Dict { ["name"] = "RuleGo MCP Server", ["version"] = "1.0.0" },
        };
    }

    /// <summary>An unknown tool is a protocol error; a tool that fails is a result marked isError.</summary>
    private async Task<string> CallToolAsync(object? id, Dict args, CancellationToken ct)
    {
        var name = Str.ToString(args.GetValueOrDefault("name"));
        if (!_tools.TryGetValue(name, out var tool)) return Reply(id, error: (-32602, $"tool '{name}' not found"));
        try { return Reply(id, Content(await tool.Call(args.GetValueOrDefault("arguments") as Dict ?? [], Context.FromToken(ct)).ConfigureAwait(false), false)); }
        catch (Exception e) when (e is not OperationCanceledException) { return Reply(id, Content(e.Message, true)); }
    }

    private static Dict Content(string text, bool isError)
    {
        var d = new Dict { ["content"] = new List<object?> { new Dict { ["type"] = "text", ["text"] = text } } };
        if (isError) d["isError"] = true;
        return d;
    }

    private static string Reply(object? id, object? result = null, (int Code, string Message)? error = null)
    {
        var d = new Dict { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is { } e) d["error"] = new Dict { ["code"] = e.Code, ["message"] = e.Message }; else d["result"] = result;
        return GoJson.Serialize(d);
    }

    private void NotifyListChanged() { foreach (var c in _sessions.Values) c.Writer.TryWrite("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}"""); }

    /// <summary>HTTP+SSE transport: the stream announces where to POST, and replies arrive on the stream.</summary>
    public async Task ServeSseAsync(HttpContext http, string messagePath)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<string>();
        _sessions[sessionId] = channel;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        try
        {
            await http.Response.WriteAsync($"event: endpoint\ndata: {messagePath}?sessionId={sessionId}\n\n", http.RequestAborted).ConfigureAwait(false);
            await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
            await foreach (var m in channel.Reader.ReadAllAsync(http.RequestAborted).ConfigureAwait(false))
            {
                await http.Response.WriteAsync($"event: message\ndata: {m}\n\n", http.RequestAborted).ConfigureAwait(false);
                await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally { _sessions.TryRemove(sessionId, out _); }
    }

    public async Task PostMessageAsync(HttpContext http)
    {
        if (!_sessions.TryGetValue(http.Request.Query["sessionId"].ToString(), out var channel)) { http.Response.StatusCode = 400; await http.Response.WriteAsync("Invalid session ID").ConfigureAwait(false); return; }
        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync(http.RequestAborted).ConfigureAwait(false);
        // The reply goes to the SSE stream, so the POST is acknowledged immediately.
        _ = Task.Run(async () => { if (await HandleAsync(body, CancellationToken.None).ConfigureAwait(false) is { } reply) channel.Writer.TryWrite(reply); });
        http.Response.StatusCode = 202;
    }

    /// <summary>Streamable HTTP transport (stateless): one request, one JSON reply.</summary>
    public async Task PostStreamableAsync(HttpContext http)
    {
        using var reader = new StreamReader(http.Request.Body);
        if (await HandleAsync(await reader.ReadToEndAsync(http.RequestAborted).ConfigureAwait(false), http.RequestAborted).ConfigureAwait(false) is not { } reply) { http.Response.StatusCode = 202; return; }
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(reply, http.RequestAborted).ConfigureAwait(false);
    }
}
