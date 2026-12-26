using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MQTTnet.Server;
using RuleGo.Components.External;
using RuleGo.Endpoints.Net;
namespace RuleGo.Tests.Endpoints;

/// <summary>
/// Transport paths that were previously unverified: unix sockets, an authenticating HTTP proxy,
/// SMTP over TLS and STARTTLS, and MQTT over TLS.
/// </summary>
public class TransportPathTests
{
    private static X509Certificate2 SelfSigned(out string certPem, out string keyPem)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        certPem = cert.ExportCertificatePem();
        keyPem = rsa.ExportPkcs8PrivateKeyPem();
        // Re-import through PKCS#12 so SChannel on Windows can use the private key for a server handshake.
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    [Fact]
    public async Task UnixSocket_EndpointAndNode()
    {
        var path = Path.Combine(Path.GetTempPath(), "rulego-" + T.Id() + ".sock");
        var ep = Net.Ep<NetEndpoint>("endpoint/net", new() { ["protocol"] = "unix", ["server"] = path, ["encode"] = "text" });
        ConcurrentQueue<RuleMsg> got = new();
        ep.AddRouter(Net.Record("", got, "ack\n"));
        await ep.StartAsync();
        try
        {
            // A raw unix client gets the reply.
            using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await s.ConnectAsync(new UnixDomainSocketEndPoint(path), TestContext.Current.CancellationToken);
                s.Send("from-socket\n"u8);
                Assert.Equal("ack\n", await Net.Read(s));
            }
            // The net node dials the same endpoint over a unix socket.
            var r = await Net.RunNode(new NetNode(), new() { ["protocol"] = "unix", ["server"] = path }, T.Msg("M", "from-node"));
            Assert.True(r.Relation == "Success", r.Err?.ToString());
            await T.Until(() => got.Count == 2);
            Assert.Equal(["from-socket", "from-node"], got.Select(m => m.GetData()));
        }
        finally
        {
            ep.Destroy();
            File.Delete(path);
        }
    }

    /// <summary>restApiCall through an HTTP proxy that demands Basic credentials.</summary>
    [Fact]
    public async Task RestApiCall_ThroughAuthenticatingProxy()
    {
        var port = Net.Port();
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var seen = new ConcurrentQueue<string>();
        using var cts = new CancellationTokenSource();
        var proxy = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(cts.Token); } catch (OperationCanceledException) { return; }
                using (c)
                {
                    var stream = c.GetStream();
                    var r = new StreamReader(stream);
                    while (true)
                    {
                        var request = await r.ReadLineAsync();
                        if (request is null) break;
                        var headers = new List<string>();
                        while (await r.ReadLineAsync() is { Length: > 0 } h) headers.Add(h);
                        var len = headers.Select(h => h.Split(':', 2)).Where(p => p[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(p => int.Parse(p[1].Trim())).FirstOrDefault();
                        var body = new char[len];
                        if (len > 0) await r.ReadBlockAsync(body);
                        var auth = headers.FirstOrDefault(h => h.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase));
                        seen.Enqueue(request + (auth is null ? "" : " | " + auth));
                        var reply = auth is null
                            ? "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"t\"\r\nContent-Length: 0\r\n\r\n"
                            : $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {7 + len}\r\n\r\nproxied{new string(body)}";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
                    }
                }
            }
        }, TestContext.Current.CancellationToken);
        var conf = new Configuration
        {
            // The target name does not resolve: a reply can only come from the proxy.
            ["restEndpointUrlPattern"] = "http://target.invalid/api?x=1", ["requestMethod"] = "POST",
            ["enableProxy"] = true, ["proxyScheme"] = "http", ["proxyHost"] = "127.0.0.1", ["proxyPort"] = port, ["proxyUser"] = "u", ["proxyPassword"] = "p:w",
        };
        var res = await Net.RunNode(new RestApiCallNode(), conf, T.Msg("M", "{\"a\":1}"));
        await cts.CancelAsync();
        l.Stop();
        Assert.True(res.Relation == "Success", res.Err?.ToString());
        Assert.Equal("proxied{\"a\":1}", res.Msg.GetData());
        var expected = "Basic " + Convert.ToBase64String("u:p:w"u8.ToArray());
        Assert.Contains(seen, s => s.StartsWith("POST http://target.invalid/api?x=1 HTTP/1.1", StringComparison.Ordinal) && s.EndsWith(expected, StringComparison.Ordinal));
    }

    /// <summary>A scripted SMTP server; <paramref name="implicitTls"/> wraps the connection in TLS from the start, otherwise it offers STARTTLS.</summary>
    private static Task Smtp(TcpListener l, X509Certificate2 cert, bool implicitTls, ConcurrentQueue<string> log) => Task.Run(async () =>
    {
        using var c = await l.AcceptTcpClientAsync();
        Stream stream = c.GetStream();
        if (implicitTls)
        {
            var ssl = new SslStream(stream);
            await ssl.AuthenticateAsServerAsync(cert);
            stream = ssl;
            log.Enqueue("<tls>");
        }
        var r = new StreamReader(stream);
        var w = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await w.WriteLineAsync("220 test");
        var (inData, secure) = (false, implicitTls);
        while (true)
        {
            string? line;
            try { line = await r.ReadLineAsync(); } catch (IOException) { log.Enqueue("<closed>"); return; }
            if (line is null) { log.Enqueue("<closed>"); return; }
            log.Enqueue(line);
            if (inData) { if (line == ".") { inData = false; await w.WriteLineAsync("250 ok"); } continue; }
            if (line.StartsWith("EHLO", StringComparison.Ordinal))
            {
                await w.WriteLineAsync("250-test");
                if (!secure) await w.WriteLineAsync("250-STARTTLS");
                await w.WriteLineAsync("250 AUTH PLAIN");
            }
            else if (line == "STARTTLS")
            {
                await w.WriteLineAsync("220 go ahead");
                var ssl = new SslStream(c.GetStream());
                try { await ssl.AuthenticateAsServerAsync(cert); }
                catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { log.Enqueue("<handshake rejected>"); return; }
                log.Enqueue("<tls>");
                (stream, secure) = (ssl, true);
                r = new StreamReader(stream);
                w = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
            }
            else if (line.StartsWith("AUTH", StringComparison.Ordinal)) await w.WriteLineAsync(secure ? "235 ok" : "538 encryption required");
            else if (line == "DATA") { inData = true; await w.WriteLineAsync("354 go"); }
            else if (line == "QUIT") { await w.WriteLineAsync("221 bye"); return; }
            else await w.WriteLineAsync("250 ok");
        }
    });

    [Fact]
    public async Task SendEmail_VerifiesCertificate_UnlessInsecureSkipVerify()
    {
        using var cert = SelfSigned(out _, out _);
        Configuration Conf(int port, bool tls, bool skipVerify = false) => new()
        {
            ["smtpHost"] = "127.0.0.1", ["smtpPort"] = port, ["username"] = "u", ["password"] = "p", ["enableTls"] = tls,
            ["insecureSkipVerify"] = skipVerify,
            ["email"] = new Dict { ["from"] = "a@x.com", ["to"] = "b@x.com", ["subject"] = "S", ["body"] = "secret body" },
        };

        // enableTls: TLS from the first byte, and the certificate is verified. A self-signed
        // certificate is refused before credentials or the body are sent.
        var port = Net.Port();
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        var log = new ConcurrentQueue<string>();
        var server = Smtp(l, cert, implicitTls: true, log);
        var r = await Net.RunNode(new SendEmailNode(), Conf(port, true), T.Msg("M", "{}"));
        Assert.Equal("Failure", r.Relation);
        await server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        l.Stop();
        Assert.DoesNotContain(log, s => s.StartsWith("AUTH", StringComparison.Ordinal) || s == "secret body");

        // insecureSkipVerify: the user accepts any certificate, as for restApiCall and the WebSocket node.
        port = Net.Port();
        l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        log = new ConcurrentQueue<string>();
        server = Smtp(l, cert, implicitTls: true, log);
        r = await Net.RunNode(new SendEmailNode(), Conf(port, true, skipVerify: true), T.Msg("M", "{}"));
        Assert.True(r.Relation == "Success", r.Err?.ToString());
        await server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        l.Stop();
        Assert.Equal("<tls>", log.First());
        Assert.Contains(log, s => s.StartsWith("AUTH", StringComparison.Ordinal));
        Assert.Contains("secret body", log);

        // Without enableTls, an offered STARTTLS is used and the certificate is verified, as Go's smtp.SendMail does.
        // A self-signed certificate is refused, so neither credentials nor the body cross the wire.
        port = Net.Port();
        l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        log = new ConcurrentQueue<string>();
        server = Smtp(l, cert, implicitTls: false, log);
        r = await Net.RunNode(new SendEmailNode(), Conf(port, false), T.Msg("M", "{}"));
        Assert.Equal("Failure", r.Relation);
        await server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        l.Stop();
        Assert.Contains("STARTTLS", log);
        Assert.DoesNotContain(log, s => s.StartsWith("AUTH", StringComparison.Ordinal) || s == "secret body");
    }

    /// <summary>restApiCall verifies the server certificate by default; insecureSkipVerify accepts a self-signed one.</summary>
    [Fact]
    public async Task RestApiCall_VerifiesCertificate_UnlessInsecureSkipVerify()
    {
        using var cert = SelfSigned(out _, out _);
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requests = new ConcurrentQueue<string>();
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync(stop.Token);
                try
                {
                    using var ssl = new SslStream(c.GetStream());
                    await ssl.AuthenticateAsServerAsync(cert);
                    var r = new StreamReader(ssl);
                    if (await r.ReadLineAsync(stop.Token) is not { } request) continue;
                    requests.Enqueue(request);
                    while (await r.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                    await ssl.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nsecure"u8.ToArray(), stop.Token);
                }
                catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { }
            }
        }, stop.Token);
        Configuration Conf(bool? skip)
        {
            var conf = new Configuration { ["restEndpointUrlPattern"] = $"https://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}/t", ["requestMethod"] = "GET" };
            if (skip is { } s) conf["insecureSkipVerify"] = s;
            return conf;
        }

        foreach (bool? skip in new bool?[] { null, false })
        {
            var refused = await Net.RunNode(new RestApiCallNode(), Conf(skip), T.Msg("M", "{}"));
            Assert.Equal("Failure", refused.Relation);
            Assert.Empty(requests);
        }
        var accepted = await Net.RunNode(new RestApiCallNode(), Conf(true), T.Msg("M", "{}"));
        Assert.True(accepted.Relation == "Success", accepted.Err?.ToString());
        Assert.Equal("secure", accepted.Msg.GetData());
        Assert.Equal("GET /t HTTP/1.1", Assert.Single(requests));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
        l.Stop();
    }

    [Fact]
    public async Task Mqtt_TlsHandshake_WithCaFile()
    {
        using var cert = SelfSigned(out var certPem, out var keyPem);
        var dir = Directory.CreateTempSubdirectory("rulego-mqtls").FullName;
        File.WriteAllText(Path.Combine(dir, "ca.pem"), certPem);
        File.WriteAllText(Path.Combine(dir, "c.pem"), certPem);
        File.WriteAllText(Path.Combine(dir, "k.pem"), keyPem);
        var port = Net.Port();
        using var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithoutDefaultEndpoint().WithEncryptedEndpoint().WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointPort(port)
            .WithEncryptionCertificate(cert).WithEncryptionSslProtocol(System.Security.Authentication.SslProtocols.Tls12).Build());
        await broker.StartAsync();
        try
        {
            var conf = new MqttConfiguration { Server = $"ssl://127.0.0.1:{port}", Qos = 1, CaFile = Path.Combine(dir, "ca.pem"), CertFile = Path.Combine(dir, "c.pem"), CertKeyFile = Path.Combine(dir, "k.pem") };
            var c = await MqttClientWrapper.ConnectAsync(conf, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(c.IsConnected);
            ConcurrentQueue<MqttMessage> got = new();
            await c.RegisterHandlerAsync("tls/#", 1, m => { got.Enqueue(m); return Task.CompletedTask; });
            await c.PublishAsync("tls/a", 1, "over tls"u8.ToArray());
            await T.Until(() => got.Count == 1);
            Assert.Equal("over tls", Encoding.UTF8.GetString(got.Single().Payload));
            c.Dispose();

            // The same broker is refused when the CA file does not vouch for it.
            using var other = SelfSigned(out var otherPem, out _);
            File.WriteAllText(Path.Combine(dir, "other.pem"), otherPem);
            await Assert.ThrowsAnyAsync<Exception>(() => MqttClientWrapper.ConnectAsync(new MqttConfiguration { Server = conf.Server, CaFile = Path.Combine(dir, "other.pem") }, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        }
        finally
        {
            await broker.StopAsync();
            Directory.Delete(dir, true);
        }
    }
}
