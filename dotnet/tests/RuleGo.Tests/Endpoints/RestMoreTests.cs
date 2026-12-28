using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
namespace RuleGo.Tests.Endpoints;

/// <summary>Rest endpoint behaviour from rest_test.go not covered by RestEndpointTests, plus rulego_test.go.</summary>
public class RestMoreTests
{
    [Fact]
    public void RouteTable_EmptyPath_MatchesNothing_WithoutThrowing()
    {
        var t = new RuleGo.Endpoints.Rest.RouteTable();
        t.Add("GET", "/", (_, _) => Task.CompletedTask);
        var (handler, args, allowed) = t.Match("GET", "");
        Assert.NotNull(handler); // "" is the root, as an empty segment list
        Assert.Empty(args);
        Assert.Empty(allowed);
    }

    private static RestEndpoint New(int port, Configuration? c = null)
    {
        c ??= [];
        c["server"] = $"127.0.0.1:{port}";
        return Net.Ep<RestEndpoint>(RestEndpoint.TypeName, c);
    }

    private static Router Say(string path, string text) => new Router().From(path).Transform((_, e) => { e.Out.SetBody(Encoding.UTF8.GetBytes(text)); return true; }).End();
    private static readonly HttpClient Client = new();

    [Fact]
    public async Task HandlerErrorsAre500_DisabledIs404_HeadersAndStatusOnce()
    {
        var port = Net.Port();
        var ep = New(port);
        var off = Say("/off", "x");
        ep.Map("GET", new Router().From("/panic").Transform((_, _) => throw new InvalidOperationException("secret detail")).End(), off,
            new Router().From("/hdr").Transform((_, e) =>
            {
                e.Out.SetHeader("X-A", "1");
                e.Out.AddHeader("X-A", "2");
                e.Out.SetHeader("X-B", "b");
                e.Out.DelHeader("X-B");
                e.Out.SetStatusCode(201);
                e.Out.SetBody("body"u8.ToArray());
                e.Out.SetStatusCode(500); // too late: the header went out with the body
                return true;
            }).End());
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        using (var r = await Client.GetAsync(b + "/panic", TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
            Assert.DoesNotContain("secret detail", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        using (var r = await Client.GetAsync(b + "/hdr", TestContext.Current.CancellationToken))
        {
            Assert.Equal((HttpStatusCode.Created, "body"), (r.StatusCode, await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
            Assert.Equal(["1", "2"], r.Headers.GetValues("X-A").SelectMany(v => v.Split(", ")));
            Assert.False(r.Headers.Contains("X-B"));
        }
        Assert.Equal("x", await Client.GetStringAsync(b + "/off", TestContext.Current.CancellationToken));
        off.Disable(true);
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(b + "/off", TestContext.Current.CancellationToken)).StatusCode);
        ep.Destroy();
    }

    /// <summary>Go TestRouterId, TestRestEndpointConfig, TestRestMetaMethods, TestRestCors (normal requests), TestRestMessageUnitBranches.</summary>
    [Fact]
    public async Task RouterIds_PathConversion_CorsOnRequests_MessageData()
    {
        var port = Net.Port();
        var ep = New(port, new() { ["allowCors"] = true });
        Assert.Equal($"127.0.0.1:{port}", ep.Id);
        Assert.Equal("endpoint", ((ICategory)ep).Category);
        Assert.NotNull(ep.Def().RouterForm?.From);
        Assert.Equal("router can not nil", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(null!, "GET")).Message);
        Assert.Equal("r1", ep.AddRouter(new Router { Id = "r1" }.From("/device/info").Transform((_, _) => true).End(), "POST"));
        ep.RemoveRouter("r1");
        Assert.Equal("POST:/device/info", ep.AddRouter(new Router().From("/device/info").Transform((_, _) => true).End(), "POST"));
        ep.RemoveRouter("POST:/device/info");
        Assert.Equal("router: GET:/device/info not found", Assert.ThrowsAny<RuleGoException>(() => ep.RemoveRouter("GET:/device/info")).Message);
        Assert.Equal(("/api/device/:id", "/api/files/*filepath", "/plain"), (RestEndpoint.ConvertPath("/api/device/{id}"), RestEndpoint.ConvertPath("/api/files/*filepath"), RestEndpoint.ConvertPath("/plain")));

        // GET: query parameters become a JSON body; POST: JSON or text by content type.
        ConcurrentQueue<RuleMsg> got = new();
        ep.Map("GET", new Router().From("/api/:id").Transform((_, e) => { got.Enqueue(e.In.GetMsg()!.Copy()); Assert.Equal("42", e.In.GetParam("id")); e.Out.SetBody("ok"u8.ToArray()); return true; }).End());
        ep.Map("POST", new Router().From("/api").Transform((_, e) => { got.Enqueue(e.In.GetMsg()!.Copy()); e.Out.SetBody([]); return true; }).End());
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        using (var r = await Client.GetAsync(b + "/api/42?aa=xx&bb=1&bb=2", TestContext.Current.CancellationToken))
        {
            Assert.Equal("ok", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal("*", r.Headers.GetValues("Access-Control-Allow-Origin").Single()); // CORS header on a normal request too
        }
        var query = got.Single();
        Assert.Equal(DataTypes.Json, query.DataType);
        Assert.Equal(["1", "2"], ((List<object?>)((Dict)GoJson.Parse(query.GetData())!)["bb"]!).Cast<string>());
        got.Clear();
        using (var r = await Client.PostAsync(b + "/api", new StringContent("""{"a":1}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken)) Assert.Equal("", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using (var r = await Client.PostAsync(b + "/api", new StringContent("plain"), TestContext.Current.CancellationToken)) { }
        Assert.Equal([(DataTypes.Json, """{"a":1}"""), (DataTypes.Text, "plain")], got.Select(m => (m.DataType, m.GetData())));
        ep.Destroy();
    }

    /// <summary>Go TestRebuildKeepsStaticFilesAndGlobalOPTIONS, TestRebuildSkipsDisabledRouters, TestRebuildRouterLiveEffect.</summary>
    [Fact]
    public async Task GlobalOptions_And_StaticFiles_SurviveRouteChanges_DisabledSkipped()
    {
        var port = Net.Port();
        var dir = Directory.CreateTempSubdirectory("rulego-static").FullName;
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>hello</h1>");
        var ep = New(port, new() { ["allowCors"] = true });
        ep.RegisterStaticFiles("/static/*filepath=" + dir);
        ep.GlobalOptions(c => { c.Response.Headers["X-Custom-Options"] = "yes"; c.Response.StatusCode = 204; return Task.CompletedTask; });
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        ep.Map("GET", Say("/api/late", "ok")); // a runtime change
        var off = Say("/api/off", "x");
        ep.Map("GET", off);
        off.Disable(true);
        Assert.Equal("<h1>hello</h1>", await Client.GetStringAsync(b + "/static/index.html", TestContext.Current.CancellationToken));
        Assert.Equal("ok", await Client.GetStringAsync(b + "/api/late", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(b + "/api/off", TestContext.Current.CancellationToken)).StatusCode);
        using (var o = await Client.SendAsync(new HttpRequestMessage(HttpMethod.Options, b + "/api/late"), TestContext.Current.CancellationToken))
            Assert.Equal((HttpStatusCode.NoContent, "yes"), (o.StatusCode, o.Headers.GetValues("X-Custom-Options").Single()));
        ep.RemoveRouter("GET:/api/late");
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(b + "/api/late", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal("<h1>hello</h1>", await Client.GetStringAsync(b + "/static/index.html", TestContext.Current.CancellationToken));
        ep.Destroy();
        Directory.Delete(dir, true);
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("connection reset");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => throw new IOException("connection reset");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new IOException("connection reset");
    }

    /// <summary>Go TestResponseMessageHeaderModifierMethods and TestResponseMessageSetBodyDoesNotPanicOnClosedWriter.</summary>
    [Fact]
    public void ResponseHeaders_And_BrokenWriterBecomesError()
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var res = new RestResponseMessage(http);
        res.SetHeader("Content-Type", "text/event-stream");
        res.AddHeader("X-Test", "value1");
        res.AddHeader("X-Test", "value2");
        res.DelHeader("X-Remove");
        res.SetMsg(RuleMsg.New(0, "", DataTypes.Text, new Metadata(), ""));
        res.GetMsg()!.Metadata.PutValue("stream", "true");
        Assert.Equal("text/event-stream", http.Response.Headers.ContentType.ToString());
        Assert.Equal(2, http.Response.Headers["X-Test"].Count);
        Assert.Equal("true", res.GetMsg()!.Metadata.GetValue("stream"));

        // A client that went away: the write fails, the body is kept and the failure becomes the response error.
        var gone = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        gone.Response.Body = new BrokenStream();
        var r2 = new RestResponseMessage(gone);
        r2.SetBody("stream chunk"u8.ToArray());
        r2.Flush();
        Assert.Equal("stream chunk", Encoding.UTF8.GetString(r2.Body()));
        Assert.IsType<IOException>(r2.Error);
    }

    [Fact]
    public async Task RoutesChangeUnderTraffic()
    {
        var port = Net.Port();
        var ep = New(port);
        ep.Map("GET", Say("/stable", "ok"));
        ep.RegisterHandler("GET", "/raw", (c, _) => Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(c.Response, "raw"));
        await ep.StartAsync();
        var b = $"http://127.0.0.1:{port}";
        using var cts = new CancellationTokenSource();
        var traffic = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { while (!cts.IsCancellationRequested) Assert.Equal("ok", await Client.GetStringAsync(b + "/stable")); })).ToArray();
        for (var i = 0; i < 100; i++)
        {
            ep.Map("GET", Say("/dyn", "dyn" + i));
            if (i % 20 == 0) Assert.Equal("dyn" + i, await Client.GetStringAsync(b + "/dyn", TestContext.Current.CancellationToken));
            ep.RemoveRouter("GET:/dyn");
        }
        await cts.CancelAsync();
        await Task.WhenAll(traffic);
        Assert.Equal("raw", await Client.GetStringAsync(b + "/raw", TestContext.Current.CancellationToken));
        ep.UnregisterHandler("GET", "/raw");
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(b + "/raw", TestContext.Current.CancellationToken)).StatusCode);
        ep.Destroy();
    }

    [Fact]
    public async Task BadRoutersAreRejected_WithoutBreakingOthers()
    {
        var port = Net.Port();
        var ep = New(port);
        Assert.Equal("need to specify HTTP method", Assert.ThrowsAny<RuleGoException>(() => ep.AddRouter(Say("/x", "x"))).Message);
        var dir = Directory.CreateTempSubdirectory("rulego-static").FullName;
        File.WriteAllText(Path.Combine(dir, "a.txt"), "static content");
        ep.RegisterStaticFiles("/ui/*filepath=" + dir);
        ep.Map("GET", Say("/api/{id}/a", "a"));
        await ep.StartAsync();
        // ":name" conflicts with the existing ":id" wildcard at the same position.
        Assert.Contains("addRouter err", Assert.ThrowsAny<RuleGoException>(() => ep.Map("GET", Say("/api/:name/b", "b"))).Message);
        var b = $"http://127.0.0.1:{port}";
        Assert.Equal("a", await Client.GetStringAsync(b + "/api/1/a", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, (await Client.GetAsync(b + "/api/1/b", TestContext.Current.CancellationToken)).StatusCode);
        ep.Map("GET", Say("/other", "o"));
        Assert.Equal("static content", await Client.GetStringAsync(b + "/ui/a.txt", TestContext.Current.CancellationToken));
        Assert.Equal("o", await Client.GetStringAsync(b + "/other", TestContext.Current.CancellationToken));
        Assert.Equal(":6333", new RestEndpoint().Config.Server);
        ep.Destroy();
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Tls()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var dir = Directory.CreateTempSubdirectory("rulego-tls").FullName;
        File.WriteAllText($"{dir}/c.pem", cert.ExportCertificatePem());
        File.WriteAllText($"{dir}/k.pem", rsa.ExportPkcs8PrivateKeyPem());
        var port = Net.Port();
        var ep = New(port, new() { ["certFile"] = $"{dir}/c.pem", ["certKeyFile"] = $"{dir}/k.pem" });
        ep.Map("GET", Say("/t", "tls"));
        await ep.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, c, _, _) => c!.Thumbprint == cert.Thumbprint });
        Assert.Equal("tls", await client.GetStringAsync($"https://127.0.0.1:{port}/t", TestContext.Current.CancellationToken));
        ep.Destroy();
        await Assert.ThrowsAnyAsync<Exception>(New(Net.Port(), new() { ["certFile"] = $"{dir}/none.pem", ["certKeyFile"] = $"{dir}/none.key" }).StartAsync);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task PortInUseFails_And_LifecycleEvents()
    {
        var port = Net.Port();
        var a = New(port);
        var events = new ConcurrentQueue<string>();
        a.SetOnEvent((n, _) => events.Enqueue(n));
        await a.StartAsync();
        Assert.Contains(EndpointEvents.InitServer, events);
        Assert.Equal(NodeStatus.Connected, a.ConnectionStatus().Status);
        await Assert.ThrowsAnyAsync<Exception>(New(port).StartAsync);
        a.Destroy();
        var again = New(port);
        await again.StartAsync();
        again.Destroy();
    }

    /// <summary>Go TestRestServerLifecycle and TestRestRegisterStaticFiles: Restart keeps routes, static files and custom handlers.</summary>
    [Fact]
    public async Task Restart_KeepsRoutesStaticFilesAndHandlers()
    {
        var port = Net.Port();
        var dir = Directory.CreateTempSubdirectory("rulego-static").FullName;
        File.WriteAllText(Path.Combine(dir, "a.txt"), "static content");
        var ep = New(port);
        var events = new ConcurrentQueue<string>();
        ep.SetOnEvent((n, _) => events.Enqueue(n));
        ep.RegisterStaticFiles("/ui/*filepath=" + dir);
        ep.Map("GET", Say("/api", "api"));
        ep.RegisterHandler("GET", "/raw", (c, _) => Microsoft.AspNetCore.Http.HttpResponseWritingExtensions.WriteAsync(c.Response, "raw"));
        await ep.StartAsync();
        using var http = T.Http();
        Assert.True(ep.Started);
        var b = $"http://127.0.0.1:{port}";
        Assert.Equal("static content", await http.GetStringAsync(b + "/ui/a.txt", TestContext.Current.CancellationToken));
        using var kept = new TcpClient();
        await kept.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        await kept.GetStream().WriteAsync("GET /api HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
        using var reply = new StreamReader(kept.GetStream());
        Assert.Equal("HTTP/1.1 200 OK", await reply.ReadLineAsync(TestContext.Current.CancellationToken));
        await ep.RestartAsync();
        // The restart also closes connections that clients keep open.
        Assert.Contains("api", await reply.ReadToEndAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(ep.Started);
        Assert.Equal(("static content", "api", "raw"), (await http.GetStringAsync(b + "/ui/a.txt", TestContext.Current.CancellationToken), await http.GetStringAsync(b + "/api", TestContext.Current.CancellationToken), await http.GetStringAsync(b + "/raw", TestContext.Current.CancellationToken)));
        Assert.Equal([EndpointEvents.InitServer, EndpointEvents.CompletedServer, EndpointEvents.InitServer], events);
        ep.Destroy();
        Assert.False(ep.Started);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task RulesFacade()
    {
        var id = T.Id();
        var e = Rules.New(id, T.Chain(id, [T.Js("s1")], []), Options.WithConfig(Rules.NewConfig()));
        Assert.Same(e, Rules.Get(id));
        Assert.Contains(id, Rules.Engines.Select(x => x.Key));
        var end = 0;
        e.ReloadSelf(T.Chain(id, [T.Js("s1")], []), Options.WithConfig(Rules.NewConfig(c => c.OnEnd = (_, _, _, _) => Interlocked.Increment(ref end))));
        Rules.OnMsg(T.Msg("M", "{}"));
        await T.Until(() => end == 1);
        Rules.Del(id);
        Assert.Null(Rules.Get(id));
        Assert.NotNull(Rules.Registry.NewNode("jsFilter"));
    }
}
