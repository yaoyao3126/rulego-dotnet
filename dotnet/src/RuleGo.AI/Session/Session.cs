using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Session;

public static class SessionScopes
{
    public const string Main = "main", PerPeer = "per_peer", PerChannelPeer = "per_channel_peer", PerAccountChannelPeer = "per_account_channel_peer", Thread = "thread", Task = "task";
}

public static class SessionStates
{
    public const string Active = "active", Idle = "idle", Compacted = "compacted", Archived = "archived";
}

public sealed record ToolCallInfo([property: JsonName("id")] string Id, [property: JsonName("name")] string Name, [property: JsonName("arguments")] string Arguments);

public sealed class SessionMessage
{
    public string Id { get; set; } = "";
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    /// <summary>Image URLs only, never base64.</summary>
    public List<string>? Images { get; set; }
    public int TokenCount { get; set; }
    public bool IsCompacted { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<ToolCallInfo>? ToolCalls { get; set; }
    public string ToolCallId { get; set; } = "";

    public static SessionMessage Create(string role, string content, int tokens = 0) =>
        new() { Id = SessionIds.NewMessageId(), Role = role, Content = content, TokenCount = tokens, CreatedAt = DateTime.Now };

    public SessionMessage Clone()
    {
        var c = (SessionMessage)MemberwiseClone();
        c.Images = Images is null ? null : [.. Images];
        c.ToolCalls = ToolCalls is null ? null : [.. ToolCalls];
        return c;
    }
}

public sealed class SessionMetadata
{
    [JsonName("title")] public string Title { get; set; } = "";
    [JsonName("model"), OmitEmpty] public string Model { get; set; } = "";
    /// <summary>Session-level overrides of request fields, e.g. thinking.type or reasoning_effort.</summary>
    [JsonName("extraFields"), OmitEmpty] public Dict? ExtraFields { get; set; }
    [JsonName("totalTokenCount")] public int TotalTokenCount { get; set; }
    [JsonName("messageCount")] public int MessageCount { get; set; }

    public SessionMetadata Clone() => new() { Title = Title, Model = Model, ExtraFields = ExtraFields is null ? null : new(ExtraFields), TotalTokenCount = TotalTokenCount, MessageCount = MessageCount };
}

/// <summary>One conversation's history and state (Go: session.Session).</summary>
public sealed class AgentSession
{
    private readonly Lock _lock = new();
    public string Key { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Scope { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public List<SessionMessage> Messages { get; set; } = [];
    public string CompactedSummary { get; set; } = "";
    public SessionMetadata Metadata { get; set; } = new();
    public string State { get; set; } = SessionStates.Active;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime LastActivityAt { get; set; }

    public void AddMessage(SessionMessage msg)
    {
        lock (_lock)
        {
            Messages.Add(msg);
            Metadata.MessageCount++;
            Metadata.TotalTokenCount += msg.TokenCount;
            UpdatedAt = LastActivityAt = DateTime.Now;
        }
    }

    public int MessageCount => Messages.Count;
    public int TotalTokenCount => Metadata.TotalTokenCount;

    public void SetState(string state)
    {
        lock (_lock) { State = state; UpdatedAt = DateTime.Now; }
    }

    public void UpdateActivity()
    {
        lock (_lock) UpdatedAt = LastActivityAt = DateTime.Now;
    }

    public bool ShouldCompact(CompactionConfig c) =>
        c.Enabled && Metadata.MessageCount >= c.MinMessagesToCompact && Metadata.TotalTokenCount >= (int)(c.MaxTokenCount * c.TriggerThreshold);

    public bool ShouldPrune(PruningConfig c) => c.Enabled && Messages.Count > c.KeepRecentCount;

    /// <summary>A copy with the given messages (cloned) and copied metadata.</summary>
    public AgentSession CopyWith(IEnumerable<SessionMessage> messages) => new()
    {
        Key = Key, AgentId = AgentId, Channel = Channel, Scope = Scope, ScopeId = ScopeId, Messages = [.. messages.Select(m => m.Clone())],
        CompactedSummary = CompactedSummary, Metadata = Metadata.Clone(), State = State, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, LastActivityAt = LastActivityAt,
    };
}

public sealed record SessionRequest(string AgentId, string Channel, string Scope, string ScopeId, string UserId = "");

public sealed class SessionQuery
{
    public string AgentId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Scope { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public string State { get; set; } = "";
    public int Limit { get; set; }
    public int Offset { get; set; }
}

public static class PruneModes
{
    public const string Soft = "soft", Hard = "hard", CacheTtl = "cache_ttl";
}

public sealed class PruningConfig
{
    public bool Enabled { get; set; }
    public string Mode { get; set; } = PruneModes.Soft;
    public int KeepRecentCount { get; set; } = 10;
    public int MaxToolResultSize { get; set; } = 2000;
    public bool SaveToolCalls { get; set; } = true;
    public int KeepToolCallsCount { get; set; } = 5;
}

public sealed class CompactionConfig
{
    public bool Enabled { get; set; }
    public int MaxTokenCount { get; set; } = 100000;
    public double TriggerThreshold { get; set; } = 0.8;
    public int KeepRecentCount { get; set; } = 10;
    public int MinMessagesToCompact { get; set; } = 20;
}

public sealed class SessionConfig
{
    public int MaxMessages { get; set; } = 100;
    public int MaxTokenCount { get; set; } = 128000;
    public TimeSpan Ttl { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromHours(1);
    public PruningConfig? PruningConfig { get; set; } = new();
    public CompactionConfig? CompactionConfig { get; set; } = new();
}

public static class SessionErrors
{
    public static readonly RuleGoException NotFound = new("session not found"), AlreadyExists = new("session already exists"),
        InvalidKey = new("invalid session key"), StorageClosed = new("storage closed");
}

/// <summary>Session persistence (Go: session.SessionStorage).</summary>
public interface ISessionStorage
{
    void Create(AgentSession session);
    /// <summary>A copy of the session with its messages, or null when absent.</summary>
    AgentSession? Get(string key);
    void Update(AgentSession session);
    void Delete(string key);
    void AddMessage(string sessionKey, SessionMessage msg);
    List<SessionMessage> GetHistory(string sessionKey, int limit);
    List<AgentSession> List(SessionQuery? query);
}

/// <summary>Creates and reads sessions over a storage (Go: session.SessionManager).</summary>
public interface ISessionManager
{
    AgentSession GetOrCreate(SessionRequest req);
    AgentSession? Get(string key);
    void AddMessage(string sessionKey, SessionMessage msg);
    List<SessionMessage> GetHistory(string sessionKey, int limit);
    void Update(AgentSession session);
    void Delete(string key);
    List<AgentSession> List(SessionQuery? query);
    bool CompactIfNeeded(string sessionKey);
    SessionConfig Config { get; }
}

public sealed class SessionManager(ISessionStorage storage, SessionConfig? config = null) : ISessionManager
{
    public SessionConfig Config { get; } = config ?? new SessionConfig();
    public ISessionStorage Storage => storage;

    public AgentSession GetOrCreate(SessionRequest req)
    {
        var key = SessionKeys.FromRequest(req);
        if (storage.Get(key) is { } s) { s.UpdateActivity(); return s; }
        var now = DateTime.Now;
        var created = new AgentSession
        {
            Key = key, AgentId = req.AgentId, Channel = req.Channel, Scope = req.Scope, ScopeId = req.ScopeId,
            Metadata = new SessionMetadata { Title = $"Session {req.ScopeId}" }, State = SessionStates.Active, CreatedAt = now, UpdatedAt = now, LastActivityAt = now,
        };
        storage.Create(created);
        return created;
    }

    public AgentSession? Get(string key) => storage.Get(key);
    public void AddMessage(string sessionKey, SessionMessage msg) => storage.AddMessage(sessionKey, msg);
    public List<SessionMessage> GetHistory(string sessionKey, int limit) => storage.GetHistory(sessionKey, limit);
    public void Update(AgentSession session) => storage.Update(session);
    public void Delete(string key) => storage.Delete(key);
    public List<AgentSession> List(SessionQuery? query) => storage.List(query);
    public bool CompactIfNeeded(string sessionKey) => false;
}

/// <summary>In-memory storage keeping at most <c>maxMessages</c> per session (Go: session.MemoryStorage).</summary>
public sealed class MemorySessionStorage(int maxMessages = MemorySessionStorage.DefaultMaxMessages) : ISessionStorage
{
    public const int DefaultMaxMessages = 2000;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, AgentSession> _sessions = [];
    private readonly Dictionary<string, List<SessionMessage>> _messages = [];
    private readonly int _max = maxMessages <= 0 ? DefaultMaxMessages : maxMessages;

    public void Create(AgentSession session)
    {
        lock (_lock)
        {
            if (_sessions.ContainsKey(session.Key)) throw SessionErrors.AlreadyExists;
            _sessions[session.Key] = session.CopyWith([]);
            _messages[session.Key] = [];
        }
    }

    public AgentSession? Get(string key)
    {
        lock (_lock) return _sessions.TryGetValue(key, out var s) ? s.CopyWith(_messages[key]) : null;
    }

    public void Update(AgentSession session)
    {
        lock (_lock)
        {
            if (!_sessions.ContainsKey(session.Key)) throw SessionErrors.NotFound;
            _sessions[session.Key] = session.CopyWith([]);
            _messages[session.Key] = [.. session.Messages.Select(m => m.Clone())];
        }
    }

    public void Delete(string key)
    {
        lock (_lock)
        {
            if (!_sessions.Remove(key)) throw SessionErrors.NotFound;
            _messages.Remove(key);
        }
    }

    public void AddMessage(string sessionKey, SessionMessage msg)
    {
        lock (_lock)
        {
            if (!_sessions.TryGetValue(sessionKey, out var s)) throw SessionErrors.NotFound;
            var list = _messages[sessionKey];
            list.Add(msg.Clone());
            var dropped = 0;
            if (list.Count > _max)
            {
                var excess = list.Count - _max;
                dropped = list.Take(excess).Sum(m => m.TokenCount);
                list.RemoveRange(0, excess);
            }
            s.Metadata.MessageCount++;
            s.Metadata.TotalTokenCount += msg.TokenCount - dropped;
            s.UpdatedAt = s.LastActivityAt = DateTime.Now;
        }
    }

    public List<SessionMessage> GetHistory(string sessionKey, int limit)
    {
        lock (_lock)
        {
            if (!_messages.TryGetValue(sessionKey, out var list)) throw SessionErrors.NotFound;
            if (limit <= 0 || limit > list.Count) limit = list.Count;
            return [.. list.Skip(list.Count - limit).Select(m => m.Clone())];
        }
    }

    public List<AgentSession> List(SessionQuery? query)
    {
        var q = query;
        lock (_lock)
        {
            IEnumerable<AgentSession> result = _sessions.Values.Where(s => q is null ||
                ((q.AgentId.Length == 0 || s.AgentId == q.AgentId) && (q.Channel.Length == 0 || s.Channel == q.Channel) && (q.Scope.Length == 0 || s.Scope == q.Scope)
                 && (q.ScopeId.Length == 0 || s.ScopeId == q.ScopeId) && (q.State.Length == 0 || s.State == q.State)))
                .Select(s => s.CopyWith(_messages[s.Key]));
            if (q is { Offset: > 0 }) result = result.Skip(q.Offset);
            if (q is { Limit: > 0 }) result = result.Take(q.Limit);
            return [.. result];
        }
    }
}

/// <summary>Session keys "agent:{id}:channel:{ch}:scope:{scope}:{scopeId}".</summary>
public static class SessionKeys
{
    public static string Generate(string agentId, string channel, string scope, string scopeId) =>
        $"agent:{agentId}:channel:{channel}:scope:{scope}:{(scopeId.Length == 0 ? "default" : scopeId)}";

    public static string FromRequest(SessionRequest r) => Generate(r.AgentId, r.Channel, r.Scope, r.ScopeId);

    public static (string AgentId, string Channel, string Scope, string ScopeId) Parse(string key)
    {
        var p = key.Split(':');
        if (p.Length != 7 || p[0] != "agent" || p[2] != "channel" || p[4] != "scope")
            throw new RuleGoException($"invalid session key format: {key} (expected 7 parts, got {p.Length})");
        return (p[1], p[3], p[5], p[6]);
    }
}

public static class SessionIds
{
    private static string Prefix(string kind) => $"{kind}_{Guid.NewGuid().ToString()[..8]}_{DateTime.UtcNow.Ticks * 100 - DateTime.UnixEpoch.Ticks * 100}";
    public static string NewMessageId() => Prefix("msg");
    public static string NewToolCallId() => Prefix("call");
}

/// <summary>Session values carried on a context (Go: session.WithSession and friends).</summary>
public static class SessionContext
{
    private sealed record Key(string Name);
    private static readonly Key SessionKey = new("session"), SessionKeyStr = new("sessionKey"), ManagerKey = new("sessionManager"),
        AgentIdKey = new("agentId"), ChannelKey = new("channel"), UserIdKey = new("userId");

    public static AgentSession? Session(Context ctx) => ctx.Value(SessionKey) as AgentSession;
    public static string? SessionKeyOf(Context ctx) => ctx.Value(SessionKeyStr) as string;
    public static ISessionManager? Manager(Context ctx) => ctx.Value(ManagerKey) as ISessionManager;
    public static string? AgentId(Context ctx) => ctx.Value(AgentIdKey) as string;
    public static string? Channel(Context ctx) => ctx.Value(ChannelKey) as string;
    public static string? UserId(Context ctx) => ctx.Value(UserIdKey) as string;

    public static Context WithSession(this Context ctx, AgentSession s) => ctx.WithValue(SessionKey, s);
    public static Context WithSessionKey(this Context ctx, string key) => ctx.WithValue(SessionKeyStr, key);
    public static Context WithSessionManager(this Context ctx, ISessionManager m) => ctx.WithValue(ManagerKey, m);
    public static Context WithAgentId(this Context ctx, string id) => ctx.WithValue(AgentIdKey, id);
    public static Context WithChannel(this Context ctx, string ch) => ctx.WithValue(ChannelKey, ch);
    public static Context WithUserId(this Context ctx, string id) => ctx.WithValue(UserIdKey, id);

    /// <summary>Gets or creates the request's session and puts it and its identifiers on the context.</summary>
    public static (Context Ctx, AgentSession Session) NewSessionContext(Context ctx, ISessionManager sm, SessionRequest req)
    {
        var s = sm.GetOrCreate(req);
        return (ctx.WithSession(s).WithSessionKey(SessionKeys.FromRequest(req)).WithSessionManager(sm).WithAgentId(req.AgentId).WithChannel(req.Channel).WithUserId(req.UserId), s);
    }
}

/// <summary>Size limits for what sessions store of tool calls and results (Go: session/defaults.go).</summary>
public static class SessionDefaults
{
    public const int MaxMessages = 200, MaxTokenCount = 128000, KeepRecentCount = 10, TargetTokens = 76800, TargetTokensPercent = 70, MinMessagesToCompact = 20;
    public const int MaxToolResultSize = 2000, MaxToolCallArgumentSize = 500;
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(30), IdleTimeout = TimeSpan.FromHours(1);
    private static readonly string[] LargeArgumentFields = ["content", "new_content", "search", "replace", "code", "text", "body", "data"];

    public static string ProcessToolResult(string result) =>
        Utf8Text.ByteLen(result) <= MaxToolResultSize ? result : Utf8Text.Prefix(result, MaxToolResultSize) + "\n...[已截断]";

    /// <summary>Keeps tool-call arguments small but valid JSON: large text fields are cut, oversized payloads reduced to operation/path.</summary>
    public static string ProcessToolCallArguments(string arguments)
    {
        if (arguments is "" or "null" || !GoJson.TryParse(arguments, out var v) || v is not Dict p) return "{}";
        if (Utf8Text.ByteLen(arguments) <= MaxToolCallArgumentSize) return arguments;
        var modified = false;
        foreach (var f in LargeArgumentFields)
            if (p.GetValueOrDefault(f) is string s && Utf8Text.ByteLen(s) > MaxToolCallArgumentSize)
            {
                p[f] = Utf8Text.Prefix(s, MaxToolCallArgumentSize) + "...[已截断]";
                modified = true;
            }
        if (modified) return GoJson.Serialize(p);
        if (Utf8Text.ByteLen(arguments) <= MaxToolCallArgumentSize * 2) return arguments;
        var compact = GoJson.Serialize(p);
        if (Utf8Text.ByteLen(compact) <= MaxToolCallArgumentSize * 2) return compact;
        var simplified = new Dict();
        if (p.TryGetValue("operation", out var op)) simplified["operation"] = op;
        if (p.TryGetValue("path", out var path)) simplified["path"] = path;
        simplified["_truncated"] = true;
        return GoJson.Serialize(simplified);
    }

    /// <summary>Whether a tool call's arguments are worth executing: valid JSON, and bash/skill carry their required field.</summary>
    public static bool IsExecutableToolCallArgs(string toolName, string arguments)
    {
        var name = toolName.Trim();
        var args = arguments.Trim();
        if (name.Length == 0 || args.Length == 0 || args == "null" || !GoJson.TryParse(args, out var payload)) return false;
        return name switch
        {
            "bash" => payload is Dict d && d.GetValueOrDefault("command") is string c && c.Trim().Length > 0,
            "skill" => payload is Dict d2 && d2.GetValueOrDefault("skill") is string s && s.Trim().Length > 0,
            _ => true,
        };
    }
}
