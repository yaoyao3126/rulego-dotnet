using System.ComponentModel;
using System.Diagnostics;
using System.Net.WebSockets;
namespace RuleGo.AI.Tools.Browser;

public sealed class CdpException(string message, Exception? inner = null) : RuleGoException(message, inner);

/// <summary>
/// A Chrome/Chromium process driven over the DevTools protocol with flattened sessions, launched as chromedp's exec allocator does:
/// the given flags, --remote-debugging-port=0, a temporary profile unless one is given, and about:blank.
/// </summary>
internal sealed class CdpBrowser : IAsyncDisposable
{
    private const string ListeningPrefix = "DevTools listening on ";
    private readonly Process _process;
    private readonly ClientWebSocket _ws = new();
    private readonly string? _tempDir;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private long _nextId;
    private Task _reader = Task.CompletedTask;
    private int _disposed;

    private CdpBrowser(Process process, string? tempDir)
    {
        _process = process;
        _tempDir = tempDir;
    }

    public bool IsClosed => _reader.IsCompleted || _life.IsCancellationRequested;
    public CancellationToken Lifetime => _life.Token;

    /// <summary>Turns flags into arguments: true → --name, false → left out, other values → --name=value.</summary>
    public static List<string> Arguments(IEnumerable<KeyValuePair<string, object?>> flags) =>
        [.. flags.Select(f => f.Value switch
        {
            true => "--" + f.Key,
            false or null => null,
            _ => "--" + f.Key + "=" + Str.ToString(f.Value),
        }).OfType<string>()];

    public static async Task<CdpBrowser> LaunchAsync(string execPath, Dictionary<string, object?> flags, TimeSpan wsTimeout, CancellationToken ct)
    {
        string? tempDir = null;
        if (flags.GetValueOrDefault("user-data-dir") is not string { Length: > 0 })
        {
            tempDir = Directory.CreateTempSubdirectory("chromedp-runner").FullName;
            flags["user-data-dir"] = tempDir;
        }
        if (!flags.ContainsKey("remote-debugging-port")) flags["remote-debugging-port"] = "0";
        var psi = new ProcessStartInfo(execPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in Arguments(flags)) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("about:blank");
        Process process;
        try { process = Process.Start(psi) ?? throw new CdpException($"failed to start {execPath}"); }
        catch (Win32Exception e)
        {
            DeleteDir(tempDir);
            throw new CdpException($"exec: \"{execPath}\": executable file not found in $PATH ({e.Message})", e);
        }
        var browser = new CdpBrowser(process, tempDir);
        try
        {
            _ = Task.Run(async () =>
            {
                try { while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is not null) { } }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            }, CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(wsTimeout);
            var url = await ReadWsUrlAsync(process, cts.Token).ConfigureAwait(false);
            await browser._ws.ConnectAsync(new Uri(url), cts.Token).ConfigureAwait(false);
            browser._reader = Task.Run(browser.ReadLoopAsync, CancellationToken.None);
            return browser;
        }
        catch
        {
            await browser.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<string> ReadWsUrlAsync(Process process, CancellationToken ct)
    {
        var accumulated = new StringBuilder();
        while (true)
        {
            var line = await process.StandardError.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new CdpException($"chrome failed to start:\n{accumulated}");
            if (line.StartsWith(ListeningPrefix, StringComparison.Ordinal))
            {
                _ = Task.Run(async () =>
                {
                    try { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                }, CancellationToken.None);
                return line[ListeningPrefix.Length..].Trim();
            }
            accumulated.AppendLine(line);
        }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = new byte[64 << 10];
        using var message = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                var r = await _ws.ReceiveAsync(buffer, _life.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var node = JsonNode.Parse(message.GetBuffer().AsSpan(0, (int)message.Length));
                message.SetLength(0);
                if (node is JsonObject o && o["id"]?.GetValue<long>() is { } id && _pending.TryRemove(id, out var tcs)) tcs.TrySetResult(o);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException or ObjectDisposedException) { }
        foreach (var (k, tcs) in _pending)
            if (_pending.TryRemove(k, out _)) tcs.TrySetException(new CdpException("websocket closed"));
    }

    /// <summary>One command; with a session id, to that target.</summary>
    public async Task<JsonObject> SendAsync(string method, JsonObject? @params, string? sessionId, CancellationToken ct)
    {
        if (IsClosed) throw new CdpException("browser closed");
        var id = Interlocked.Increment(ref _nextId);
        var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params ?? [] };
        if (sessionId is not null) msg["sessionId"] = sessionId;
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try { await _ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
            catch (WebSocketException e) { throw new CdpException($"websocket send failed: {e.Message}", e); }
            finally { _send.Release(); }
            var resp = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            if (resp["error"] is JsonObject err)
                throw new CdpException($"{err["message"]?.GetValue<string>()} ({err["code"]?.ToJsonString()})");
            return resp["result"] as JsonObject ?? [];
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>All targets, in the browser's order.</summary>
    public async Task<List<JsonObject>> TargetsAsync(CancellationToken ct) =>
        [.. ((await SendAsync("Target.getTargets", null, null, ct).ConfigureAwait(false))["targetInfos"] as JsonArray ?? []).OfType<JsonObject>()];

    public async Task<CdpPage> AttachAsync(string targetId, CancellationToken ct)
    {
        var r = await SendAsync("Target.attachToTarget", new JsonObject { ["targetId"] = targetId, ["flatten"] = true }, null, ct).ConfigureAwait(false);
        return new CdpPage(this, targetId, r["sessionId"]!.GetValue<string>());
    }

    /// <summary>Attaches to the first page target, waiting for the browser to open it.</summary>
    public async Task<CdpPage> FirstPageAsync(CancellationToken ct)
    {
        while (true)
        {
            if ((await TargetsAsync(ct).ConfigureAwait(false)).FirstOrDefault(t => t["type"]?.GetValue<string>() == "page") is { } p)
                return await AttachAsync(p["targetId"]!.GetValue<string>(), ct).ConfigureAwait(false);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    public async Task<CdpPage> NewPageAsync(CancellationToken ct)
    {
        var r = await SendAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, null, ct).ConfigureAwait(false);
        return await AttachAsync(r["targetId"]!.GetValue<string>(), ct).ConfigureAwait(false);
    }

    private static void DeleteDir(string? dir)
    {
        if (dir is null) return;
        try { Directory.Delete(dir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendAsync("Browser.close", null, null, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { }
        await _life.CancelAsync().ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        _ws.Dispose();
        _process.Dispose();
        _send.Dispose();
        _life.Dispose();
        DeleteDir(_tempDir);
    }
}

/// <summary>A page target attached in a flattened session.</summary>
internal sealed class CdpPage(CdpBrowser browser, string targetId, string sessionId)
{
    public string TargetId => targetId;
    public CdpBrowser Browser => browser;

    public Task<JsonObject> SendAsync(string method, JsonObject? @params, CancellationToken ct) => browser.SendAsync(method, @params, sessionId, ct);

    /// <summary>The script's value (promises awaited); a thrown exception fails as chromedp reports it.</summary>
    public async Task<JsonNode?> EvaluateAsync(string expression, CancellationToken ct)
    {
        var r = await SendAsync("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true }, ct).ConfigureAwait(false);
        if (r["exceptionDetails"] is JsonObject ex)
        {
            var text = $"exception {GoJson.Serialize(ex["text"]?.GetValue<string>() ?? "")} ({ex["lineNumber"]?.ToJsonString() ?? "0"}:{ex["columnNumber"]?.ToJsonString() ?? "0"})";
            if (ex["exception"]?["description"]?.GetValue<string>() is { } d) text += ": " + d;
            throw new CdpException(text);
        }
        return r["result"]?["value"];
    }

    public async Task<string> EvaluateStringAsync(string expression, CancellationToken ct) =>
        await EvaluateAsync(expression, ct).ConfigureAwait(false) is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>Navigates and waits for the document to finish loading with a body (Navigate + WaitReady("body")).</summary>
    public async Task NavigateAsync(string url, CancellationToken ct)
    {
        var r = await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, ct).ConfigureAwait(false);
        if (r["errorText"]?.GetValue<string>() is { Length: > 0 } err) throw new CdpException($"page load error {err}");
        await Task.Delay(50, ct).ConfigureAwait(false);
        while (!await IsLoadedAsync(ct).ConfigureAwait(false)) await Task.Delay(100, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the document has finished loading and has a body.</summary>
    public async Task<bool> IsLoadedAsync(CancellationToken ct) =>
        await EvaluateAsync("document.readyState === 'complete' && !!document.body", ct).ConfigureAwait(false) is JsonValue v && v.GetValue<bool>();

    private static string XPathLiteral(string xpath) => GoJson.Serialize(xpath);

    /// <summary>Waits until the element at the XPath is rendered and visible.</summary>
    public async Task WaitVisibleAsync(string xpath, CancellationToken ct)
    {
        var script = $$"""
            (() => {
                const el = document.evaluate({{XPathLiteral(xpath)}}, document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
                if (!el || !el.isConnected) return false;
                const style = window.getComputedStyle(el);
                return el.getClientRects().length > 0 && style.visibility !== 'hidden' && style.display !== 'none';
            })()
            """;
        while (await EvaluateAsync(script, ct).ConfigureAwait(false) is not JsonValue v || !v.GetValue<bool>())
            await Task.Delay(100, ct).ConfigureAwait(false);
    }

    /// <summary>Scrolls the element into view and clicks its centre with the left mouse button.</summary>
    public async Task ClickAsync(string xpath, CancellationToken ct)
    {
        var script = $$"""
            (() => {
                const el = document.evaluate({{XPathLiteral(xpath)}}, document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
                if (!el) throw new Error("element not found");
                el.scrollIntoView({block: 'center', inline: 'center'});
                const r = el.getBoundingClientRect();
                return {x: r.left + r.width / 2, y: r.top + r.height / 2};
            })()
            """;
        var p = await EvaluateAsync(script, ct).ConfigureAwait(false) as JsonObject ?? throw new CdpException("element not found");
        var (x, y) = (p["x"]!.GetValue<double>(), p["y"]!.GetValue<double>());
        foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
        {
            var e = new JsonObject { ["type"] = type, ["x"] = x, ["y"] = y };
            if (type != "mouseMoved") { e["button"] = "left"; e["clickCount"] = 1; }
            await SendAsync("Input.dispatchMouseEvent", e, ct).ConfigureAwait(false);
        }
    }

    public async Task<byte[]> ScreenshotAsync(CancellationToken ct)
    {
        var r = await SendAsync("Page.captureScreenshot", new JsonObject { ["format"] = "png" }, ct).ConfigureAwait(false);
        return Convert.FromBase64String(r["data"]?.GetValue<string>() ?? "");
    }

    public Task ActivateAsync(CancellationToken ct) => browser.SendAsync("Target.activateTarget", new JsonObject { ["targetId"] = targetId }, null, ct);
    public Task CloseAsync(CancellationToken ct) => SendAsync("Page.close", null, ct);
}
