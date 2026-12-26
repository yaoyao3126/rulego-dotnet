using System.Net;
namespace RuleGo.Components.External;

public sealed class RestApiCallNodeConfiguration
{
    [Field("Request URL", "HTTP request URL, supports ${msg.xxx}, ${metadata.xxx}, ${global.xxx} variable substitution", Required = true)] public string RestEndpointUrlPattern { get; set; } = "";
    [Field("Request Method", "HTTP method: GET/POST/PUT/DELETE/PATCH, default POST",
        Component = """{"type":"select","options":[{"label":"GET","value":"GET"},{"label":"POST","value":"POST"},{"label":"PUT","value":"PUT"},{"label":"DELETE","value":"DELETE"},{"label":"PATCH","value":"PATCH"}]}""")]
    public string RequestMethod { get; set; } = "";
    [Field("No Request Body", "Set to true to skip sending request body")] public bool WithoutRequestBody { get; set; }
    [Field("Headers", """HTTP header key-value pairs, e.g. {"Content-Type":"application/json","Authorization":"Bearer ${global.token}"}""")] public Dictionary<string, string>? Headers { get; set; }
    [Field("Body", "Custom request body template, supports ${msg.xxx} variables. Defaults to msg JSON when empty")] public string Body { get; set; } = "";
    [Field("Timeout (ms)", "Request timeout in milliseconds, default 2000")] public int ReadTimeoutMs { get; set; }
    /// <summary>Accepts any server certificate, for self-signed ones. Off by default: the certificate is verified.</summary>
    [Field("Skip TLS Verify", "Set to true to skip HTTPS certificate verification")] public bool InsecureSkipVerify { get; set; }
    [Field("Max Parallel Requests", "Connection pool size, default 2000, 0 for unlimited")] public int MaxParallelRequestsCount { get; set; }
    [Field("Enable Proxy", "Whether to enable proxy")] public bool EnableProxy { get; set; }
    [Field("Use System Proxy", "Use system environment variable proxy settings")] public bool UseSystemProxyProperties { get; set; }
    [Field("Proxy Scheme", "Proxy protocol: http/https/socks5")] public string ProxyScheme { get; set; } = "";
    [Field("Proxy Host", "Proxy server address")] public string ProxyHost { get; set; } = "";
    [Field("Proxy Port", "Proxy server port")] public int ProxyPort { get; set; }
    [Field("Proxy Username", "Proxy authentication username")] public string ProxyUser { get; set; } = "";
    [Field("Proxy Password", "Proxy authentication password")] public string ProxyPassword { get; set; } = "";
}

/// <summary>Calls an HTTP API. Only status 200 is a success; event streams emit one message per field line.</summary>
public sealed class RestApiCallNode : NodeBase, IDesc
{
    private HttpClient? _client;
    private Template _url = null!;
    private Template? _body;
    private List<(Template Key, Template Value)> _headers = [];
    private bool _stream, _hasVar;

    public RestApiCallNodeConfiguration Config { get; } = new()
    {
        RequestMethod = "POST", MaxParallelRequestsCount = 2000, ReadTimeoutMs = 2000,
        Headers = new() { ["Content-Type"] = "application/json" },
    };
    public override string Type => "restApiCall";
    public override INode New() => new RestApiCallNode();
    public string Desc => "Send HTTP requests to external APIs. Body defaults to msg JSON, response written back to msg. Supports ${msg.xxx}, ${metadata.xxx}, ${global.xxx} substitution. Routes to Success/Failure";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.RequestMethod = Config.RequestMethod.ToUpperInvariant();
        Config.Body = Config.Body.Trim();
        _url = Template.Create(Config.RestEndpointUrlPattern);
        _headers = [.. (Config.Headers ?? []).Select(h => ((Template)new MixedTemplate(h.Key), (Template)new MixedTemplate(h.Value)))];
        if (Config.Body.Length > 0) _body = Template.Create(Config.Body);
        _hasVar = _url.HasVar || _body is { HasVar: true } || _headers.Exists(h => h.Key.HasVar || h.Value.HasVar);
        bool Sse(string h) => Config.Headers?.GetValueOrDefault(h)?.StartsWith("text/event-stream", StringComparison.Ordinal) == true;
        _stream = Sse("Accept") || Sse("Content-Type");
        _client = CreateClient(Config);
    }

    public static Uri? BuildProxyUri(string scheme, string host, int port, string user, string password)
    {
        if (scheme.Length == 0 || host.Length == 0 || port == 0) return null;
        var auth = user.Length > 0 && password.Length > 0 ? $"{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@" : "";
        return Uri.TryCreate($"{scheme}://{auth}{host}:{port}", UriKind.Absolute, out var u) ? u : null;
    }

    public static Uri? GetSystemProxy() => ((string[])["HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy"])
        .Select(Environment.GetEnvironmentVariable).Where(v => !string.IsNullOrEmpty(v))
        .Select(v => Uri.TryCreate(v, UriKind.Absolute, out var u) ? u : null).FirstOrDefault(u => u is not null);

    private static HttpClient CreateClient(RestApiCallNodeConfiguration c)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = c.MaxParallelRequestsCount > 0 ? c.MaxParallelRequestsCount : int.MaxValue,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip,
            UseProxy = false, // only an explicitly configured proxy applies
        };
        handler.SslOptions.RemoteCertificateValidationCallback = Tls.ServerCertificateCheck(c.InsecureSkipVerify);
        if (c.EnableProxy && (c.UseSystemProxyProperties ? GetSystemProxy() : BuildProxyUri(c.ProxyScheme, c.ProxyHost, c.ProxyPort, c.ProxyUser, c.ProxyPassword)) is { } uri)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(new Uri($"{uri.Scheme}://{uri.Host}:{uri.Port}"))
            {
                Credentials = uri.UserInfo.Split(':') is [var u, var p] ? new NetworkCredential(Uri.UnescapeDataString(u), Uri.UnescapeDataString(p)) : null,
            };
        }
        return new(handler) { Timeout = c.ReadTimeoutMs > 0 ? TimeSpan.FromMilliseconds(c.ReadTimeoutMs) : Timeout.InfiniteTimeSpan };
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        HttpResponseMessage? response = null;
        string? body = null;
        try
        {
            using var request = BuildRequest(_hasVar ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null, msg);
            response = await _client!.SendAsync(request, _stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ctx.Context.Token).ConfigureAwait(false);
            if (!_stream || response.StatusCode != HttpStatusCode.OK) body = await response.Content.ReadAsStringAsync(ctx.Context.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (IsRequestFailure(e))
        {
            response?.Dispose();
            await FailAsync(ctx, msg, new RuleGoException(e is TaskCanceledException { InnerException: TimeoutException t } ? t.Message : e.Message, e));
            return;
        }
        using (response) await RespondAsync(ctx, msg, response, body).ConfigureAwait(false);
    }

    private static bool IsRequestFailure(Exception e) =>
        e is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException or FormatException or IOException or ArgumentException;

    private static Task FailAsync(IRuleContext ctx, RuleMsg msg, RuleGoException err)
    {
        msg.Metadata.PutValue("errorBody", err.Message);
        return ctx.TellFailure(msg, err);
    }

    /// <summary>Method and URL, the body (the template, else the message bytes) unless disabled, and headers on the request or its content.</summary>
    private HttpRequestMessage BuildRequest(Dict? env, RuleMsg msg)
    {
        var request = new HttpRequestMessage(new HttpMethod(Config.RequestMethod), _url.ExecuteAsString(env));
        if (!Config.WithoutRequestBody)
            request.Content = new ByteArrayContent(_body is not null ? Encoding.UTF8.GetBytes(_body.ExecuteAsString(env)) : msg.GetBytes());
        foreach (var (k, v) in _headers)
        {
            var (key, value) = (k.ExecuteAsString(env), v.ExecuteAsString(env));
            if (!request.Headers.TryAddWithoutValidation(key, value)) request.Content?.Headers.TryAddWithoutValidation(key, value);
        }
        return request;
    }

    /// <summary>Status into metadata; non-200 fails (streams route Failure without an error); 200 sets the body or streams events.</summary>
    private async Task RespondAsync(IRuleContext ctx, RuleMsg msg, HttpResponseMessage response, string? body)
    {
        var code = (int)response.StatusCode;
        msg.Metadata.PutValue("status", $"{code} {response.ReasonPhrase}");
        msg.Metadata.PutValue("statusCode", code.ToString(CultureInfo.InvariantCulture));
        if (code != 200)
        {
            msg.Metadata.PutValue("errorBody", body!);
            if (_stream) await ctx.TellNext(msg, RelationTypes.Failure);
            else await ctx.TellFailure(msg, new RuleGoException(body!));
            return;
        }
        if (_stream)
        {
            await ReadStreamAsync(ctx, msg, response).ConfigureAwait(false);
            return;
        }
        msg.SetData(body!);
        await ctx.TellSuccess(msg);
    }

    internal static async Task ReadStreamAsync(IRuleContext ctx, RuleMsg msg, HttpResponseMessage response)
    {
        try
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ctx.Context.Token).ConfigureAwait(false));
            while (await reader.ReadLineAsync(ctx.Context.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0 || line[0] == ':' || line.Split(':', 2) is not [var type, var data]) continue;
                msg.Metadata.PutValue("eventType", type.Trim());
                msg.SetData(data.Trim());
                await ctx.TellSuccess(msg).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException) { await ctx.TellFailure(msg, new RuleGoException(e.Message, e)); }
    }

    public override void Destroy() => _client?.Dispose();
}
