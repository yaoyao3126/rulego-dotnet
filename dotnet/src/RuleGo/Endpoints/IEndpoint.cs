using Microsoft.AspNetCore.Http;
namespace RuleGo.Endpoints;

public static class EndpointEvents
{
    public const string Connect = "Connect", Disconnect = "Disconnect", InitServer = "InitServer", CompletedServer = "completedServer", Restart = "Restart";
}

public delegate void OnEvent(string eventName, params object?[] args);
/// <summary>One step of a route. Returning false stops the remaining steps.</summary>
public delegate bool Process(Router router, Exchange exchange);

/// <summary>Multi-value, case-insensitive headers.</summary>
public sealed class HeaderMap : Dictionary<string, List<string>>
{
    public HeaderMap() : base(StringComparer.OrdinalIgnoreCase) { }
    public string Get(string key) => TryGetValue(key, out var v) && v.Count > 0 ? v[0] : "";
    public void Set(string key, string value) => this[key] = [value];
    public void Add(string key, string value) => (TryGetValue(key, out var v) ? v : this[key] = []).Add(value);
    public void Del(string key) => Remove(key);
}

public interface IMessage
{
    byte[] Body();
    string From();
    string GetParam(string key);
    string GetHeader(string key);
    IEnumerable<KeyValuePair<string, string>> Headers();
    void SetHeader(string key, string value);
    void AddHeader(string key, string value);
    void DelHeader(string key);
    RuleMsg? GetMsg();
    void SetMsg(RuleMsg? msg);
    void SetStatusCode(int statusCode);
    void SetBody(byte[] body);
    Exception? Error { get; set; }
    void Flush();
}

/// <summary>In-memory message; protocol endpoints override what they transport.</summary>
public class MessageBase : IMessage
{
    protected HeaderMap HeaderValues { get; } = [];
    protected byte[] BodyBytes { get; set; } = [];
    private RuleMsg? _msg;
    public virtual byte[] Body() => BodyBytes;
    public virtual string From() => "";
    public virtual string GetParam(string key) => "";
    public virtual string GetHeader(string key) => HeaderValues.Get(key);
    public virtual IEnumerable<KeyValuePair<string, string>> Headers() => HeaderValues.Select(h => KeyValuePair.Create(h.Key, h.Value.FirstOrDefault() ?? ""));
    public virtual void SetHeader(string key, string value) => HeaderValues.Set(key, value);
    public virtual void AddHeader(string key, string value) => HeaderValues.Add(key, value);
    public virtual void DelHeader(string key) => HeaderValues.Del(key);
    protected virtual RuleMsg? CreateMsg() => null;
    public virtual RuleMsg? GetMsg() => _msg ??= CreateMsg();
    public virtual void SetMsg(RuleMsg? msg) => _msg = msg;
    public virtual void SetStatusCode(int statusCode) { }
    public virtual void SetBody(byte[] body) => BodyBytes = body;
    public Exception? Error { get; set; }
    public virtual void Flush() { }
}

/// <summary>A response whose transport needs the message being sent, not just its bytes.</summary>
public interface IScopedOut { IMessage Scope(RuleMsg msg); }

/// <summary>Scopes message and error to one OnEnd callback while sharing the transport.</summary>
public sealed class ScopedMessage(IMessage inner, RuleMsg? msg) : IMessage
{
    private RuleMsg? _msg = msg;
    public IMessage Inner => inner;
    public byte[] Body() => inner.Body();
    public string From() => inner.From();
    public string GetParam(string key) => inner.GetParam(key);
    public string GetHeader(string key) => inner.GetHeader(key);
    public IEnumerable<KeyValuePair<string, string>> Headers() => inner.Headers();
    public void SetHeader(string key, string value) => inner.SetHeader(key, value);
    public void AddHeader(string key, string value) => inner.AddHeader(key, value);
    public void DelHeader(string key) => inner.DelHeader(key);
    public RuleMsg? GetMsg() => _msg;
    public void SetMsg(RuleMsg? msg) => _msg = msg;
    public void SetStatusCode(int statusCode) => inner.SetStatusCode(statusCode);
    public void SetBody(byte[] body) => inner.SetBody(body);
    public Exception? Error { get; set; }
    public void Flush() => inner.Flush();
}

public sealed class Exchange(IMessage @in, IMessage @out)
{
    public IMessage In { get; } = @in;
    public IMessage Out { get; } = @out;
    public Context? Context { get; set; }
    /// <summary>Serializes response writers that run in concurrent callbacks.</summary>
    public Lock SyncRoot { get; init; } = new();
}

public interface IEndpoint : INode
{
    string Id { get; }
    void SetOnEvent(OnEvent? onEvent);
    Task StartAsync();
    void AddInterceptors(params Process[] interceptors);
    string AddRouter(Router router, params object?[] args);
    void RemoveRouter(string routerId, params object?[] args);
}

public interface IHttpEndpoint : IEndpoint
{
    IHttpEndpoint Map(string method, params Router[] routers);
    IHttpEndpoint RegisterStaticFiles(string resourceMapping);
    void RegisterHandler(string method, string path, Func<HttpContext, IReadOnlyDictionary<string, string>, Task> handler);
    void UnregisterHandler(string method, string path);
}

public interface IDynamicEndpoint : IEndpoint
{
    void SetId(string id);
    Config Config { get; set; }
    Action<Router>? RouterOptions { get; set; }
    bool Restart { get; set; }
    IChainCtx? ChainCtx { get; set; }
    RuleChain? RuleChain { get; set; }
    bool DeferredRouters { get; set; }
    void SetInterceptors(params Process[] interceptors);
    void Reload(string dsl, params Action<IDynamicEndpoint>[] opts);
    void ReloadFromDef(EndpointDsl def, params Action<IDynamicEndpoint>[] opts);
    void AddOrReloadRouter(string dsl, params Action<IDynamicEndpoint>[] opts);
    EndpointDsl Definition { get; }
    string Dsl();
    IEndpoint? Target { get; }
    void ApplyRouters();
}
