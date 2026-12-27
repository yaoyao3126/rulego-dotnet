using RuleGo.AI.Llm;
using RuleGo.AI.Tools.Common;
namespace RuleGo.AI.Tools.Browser;

/// <summary>A web search result.</summary>
public sealed record WebSearchResult(string Title, string Url, string Summary);

/// <summary>A search backend for web_search; without one the tool opens a search engine page instead.</summary>
public interface IWebSearch
{
    Task<IReadOnlyList<WebSearchResult>> TextSearchAsync(Context ctx, string query);
}

public sealed class BrowserUseConfig
{
    [Field("无头模式", "是否使用无头浏览器模式（不显示界面）")] public bool Headless { get; set; }
    [Field("禁用安全", "是否禁用浏览器安全策略")] public bool DisableSecurity { get; set; }
    [Field("额外参数", "额外的 Chromium 布尔命令行参数，如 disable-gpu, no-sandbox")] public List<string>? ExtraChromiumArgs { get; set; }
    [Field("Chromium参数", "Chromium 命令行参数（支持带值），如 lang, disable-blink-features 等")] public Dict? ChromiumFlags { get; set; }
    [Field("Chrome路径", "Chrome/Chromium 可执行文件路径（为空则自动查找）")] public string ChromeInstancePath { get; set; } = "";
    [Field("代理地址", "HTTP 代理地址，如 http://127.0.0.1:7890")] public string ProxyServer { get; set; } = "";
    [Field("用户数据目录", "Chrome 用户数据目录，用于保留登录状态和浏览数据（支持相对路径）")] public string UserDataDir { get; set; } = "";
    [Field("搜索引擎", "默认搜索引擎 (google, baidu, bing, duckduckgo) 或自定义 URL 模板")] public string SearchEngine { get; set; } = "";
    [Field("超时时间", "操作超时时间（秒），用于页面加载、元素等待等操作，默认 30 秒")] public int Timeout { get; set; }
    [JsonName("-")] public IWebSearch? SearchTool { get; set; }
    /// <summary>Answers extract_content prompts; without it the page is returned as markdown.</summary>
    [JsonName("-")] public Func<Context, List<LlmMessage>, Task<LlmMessage>>? ExtractModel { get; set; }
    [JsonName("-")] public ILogger? Logger { get; set; }

    public static BrowserUseConfig Default() => new() { Headless = true, Timeout = 30 };
    internal BrowserUseConfig Clone() => (BrowserUseConfig)MemberwiseClone();
}

public sealed record TabInfo(int Id, string TargetId, string Title, string Url);
public sealed record ScrollInfo(int PixelsAbove, int PixelsBelow, int TotalHeight);
public sealed record ElementInfo(int Index, string Description, string Type, string XPath);
public sealed record BrowserState(string Url, string Title, IReadOnlyList<TabInfo> Tabs, string InteractiveElements, ScrollInfo ScrollInfo, int ViewportHeight, string Screenshot);

/// <summary>An action's outcome; failures of the action itself are results, not errors.</summary>
public sealed record BrowserResult(string Output = "", string Error = "")
{
    public string ToJson()
    {
        var d = new Dict();
        if (Output.Length > 0) d["output"] = Output;
        if (Error.Length > 0) d["error"] = Error;
        return GoJson.Serialize(d);
    }
}

public static class BrowserActions
{
    public const string GoToUrl = "go_to_url", ClickElement = "click_element", InputText = "input_text", ScrollDown = "scroll_down", ScrollUp = "scroll_up",
        WebSearch = "web_search", Wait = "wait", ExtractContent = "extract_content", SwitchTab = "switch_tab", OpenTab = "open_tab", CloseTab = "close_tab",
        SetTimeout = "set_timeout", SetSearchEngine = "set_search_engine", SetHeadless = "set_headless";

    internal static readonly string[] Enum = [GoToUrl, ClickElement, InputText, ScrollDown, ScrollUp, Wait, ExtractContent, SwitchTab, OpenTab, CloseTab, SetTimeout, SetSearchEngine, SetHeadless, WebSearch];
}

/// <summary>The arguments of one call; absent fields are null.</summary>
public sealed record BrowserParam(string Action, string? Url = null, int? Index = null, string? Text = null, int? ScrollAmount = null, int? TabId = null,
    string? Query = null, string? Goal = null, string? Keys = null, int? Seconds = null, int? Timeout = null, string? SearchEngine = null, bool? Headless = null)
{
    /// <summary>Reads what parses; anything else is left out (Go ignores the unmarshal error).</summary>
    public static BrowserParam Parse(string json)
    {
        var d = GoJson.TryParse(json, out var v) && v is Dict m ? m : [];
        string? S(string k) => d.GetValueOrDefault(k) as string;
        int? I(string k) => d.GetValueOrDefault(k) switch { long l => (int)l, int i => i, double x when x == Math.Floor(x) => (int)x, _ => null };
        return new(S("action") ?? "", S("url"), I("index"), S("text"), I("scroll_amount"), I("tab_id"), S("query"), S("goal"), S("keys"), I("seconds"), I("timeout"),
            S("search_engine"), d.GetValueOrDefault("headless") as bool?);
    }
}

/// <summary>The browser_use tool proper (Go browseruse.Tool): one Chrome, the current tab, and the interactive elements last seen.</summary>
public sealed class BrowserTool : IInvokableTool, IAsyncDisposable
{
    public const string ToolName = "browser_use";
    private const int MaxContentLength = 50000, MaxNodes = 500, MaxElements = 100;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly BrowserUseConfig _config;
    private readonly ToolInfo _info;
    private CdpBrowser? _browser;
    private CdpPage? _page;
    private List<ElementInfo> _elements = [];
    private List<TabInfo> _tabs = [];
    private int _currentTabId;
    private string _searchEngine;
    private int _timeout;
    private bool _headless, _initialized;

    public BrowserTool(BrowserUseConfig config)
    {
        _config = config.Clone();
        _searchEngine = config.SearchEngine;
        _timeout = config.Timeout > 0 ? config.Timeout : 30;
        _headless = config.Headless;
        _info = new(ToolName, BrowserScripts.ToolDescription, Schema());
    }

    public int Timeout => _timeout;
    public string SearchEngine => _searchEngine;
    public bool Headless => _headless;
    public IReadOnlyList<ElementInfo> Elements => _elements;

    private static JsonObject Schema()
    {
        static JsonObject P(string type, string desc) => new() { ["type"] = type, ["description"] = desc };
        var action = P("string", "The browser action to perform");
        action["enum"] = new JsonArray([.. BrowserActions.Enum.Select(a => (JsonNode)a)]);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = action,
                ["url"] = P("string", "URL for 'go_to_url' or 'open_tab' actions"),
                ["index"] = P("integer", "Element index for 'click_element', 'input_text' actions"),
                ["text"] = P("string", "Text for 'input_text' actions"),
                ["scroll_amount"] = P("integer", "Pixels to scroll (positive for down, negative for up) for 'scroll_down' or 'scroll_up' actions"),
                ["tab_id"] = P("integer", "Tab ID for 'switch_tab' action"),
                ["query"] = P("string", "Search query for 'web_search' action"),
                ["goal"] = P("string", "Extraction goal for 'extract_content' action"),
                ["keys"] = P("string", "Keys to send for 'send_keys' action"),
                ["seconds"] = P("integer", "Seconds to wait for 'wait' action"),
                ["timeout"] = P("integer", "Timeout in seconds for 'set_timeout' action"),
                ["search_engine"] = P("string", "Search engine for 'set_search_engine' action (google, baidu, bing, duckduckgo)"),
                ["headless"] = P("boolean", "Headless mode for 'set_headless' action (true to hide browser, false to show)"),
            },
        };
    }

    public ToolInfo Info(Context ctx) => _info;

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        try { await EnsureInitializedAsync(ctx).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { throw new RuleGoException($"failed to initialize browser: {e.Message}", e); }
        var result = await ExecuteAsync(ctx, BrowserParam.Parse(arguments)).ConfigureAwait(false);
        return result.ToJson();
    }

    private async Task EnsureInitializedAsync(Context ctx)
    {
        await _lock.WaitAsync(ctx.Token).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                if (_browser is { IsClosed: false }) return;
                await SafeCleanupAsync().ConfigureAwait(false);
            }
            await InitializeAsync(ctx.Token).ConfigureAwait(false);
            _initialized = true;
        }
        finally { _lock.Release(); }
    }

    /// <summary>The launch flags, in chromedp's order; chromiumFlags come last and win.</summary>
    internal Dictionary<string, object?> Flags()
    {
        var f = new Dictionary<string, object?> { ["no-first-run"] = true, ["no-default-browser-check"] = true };
        if (!_config.Headless) f["headless"] = false;
        else { f["headless"] = true; f["hide-scrollbars"] = true; f["mute-audio"] = true; }
        if (_config.DisableSecurity) { f["disable-web-security"] = true; f["allow-running-insecure-content"] = true; }
        foreach (var a in _config.ExtraChromiumArgs ?? []) f[a] = true;
        foreach (var (k, v) in _config.ChromiumFlags ?? []) f[k] = v;
        if (_config.UserDataDir.Length > 0) f["user-data-dir"] = _config.UserDataDir;
        if (_config.ProxyServer.Length > 0) f["proxy-server"] = _config.ProxyServer;
        return f;
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        if (_browser is not null) await SafeCleanupAsync().ConfigureAwait(false);
        var path = _config.ChromeInstancePath.Length > 0 ? _config.ChromeInstancePath : ChromeFinder.Find() is { Length: > 0 } p ? p : "google-chrome";
        try
        {
            _browser = await CdpBrowser.LaunchAsync(path, Flags(), TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            _page = await _browser.FirstPageAsync(ct).ConfigureAwait(false);
        }
        catch (CdpException e) when (e.Message.Contains("executable file not found", StringComparison.Ordinal))
        {
            throw new RuleGoException($"Chrome browser not found. Please install Google Chrome or Chromium to use this tool.\nError: {e.Message}\n\nTips: You can install Chrome manually or specify the path in the configuration.", e);
        }
        catch (Exception e) when (e is CdpException or System.Net.WebSockets.WebSocketException or IOException)
        {
            throw new RuleGoException($"failed to start browser: {e.Message}", e);
        }
        try { await UpdateTabsAsync(ct).ConfigureAwait(false); }
        catch (CdpException e) { throw new RuleGoException($"failed to update tab info: {e.Message}", e); }
    }

    private async Task UpdateTabsAsync(CancellationToken ct)
    {
        var targets = await _browser!.TargetsAsync(ct).ConfigureAwait(false);
        _tabs = [.. targets.Select((t, i) => (t, i)).Where(x => x.t["type"]?.GetValue<string>() == "page")
            .Select(x => new TabInfo(x.i, x.t["targetId"]?.GetValue<string>() ?? "", x.t["title"]?.GetValue<string>() ?? "", x.t["url"]?.GetValue<string>() ?? ""))];
    }

    private CancellationTokenSource Deadline(TimeSpan? limit = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_browser?.Lifetime ?? CancellationToken.None);
        cts.CancelAfter(limit ?? TimeSpan.FromSeconds(_timeout));
        return cts;
    }

    private static string Reason(Exception e) => e is OperationCanceledException ? "context deadline exceeded" : e.Message;

    /// <summary>Runs one action (Go Tool.Execute).</summary>
    public async Task<BrowserResult> ExecuteAsync(Context ctx, BrowserParam p)
    {
        await _lock.WaitAsync(ctx.Token).ConfigureAwait(false);
        try
        {
            return p.Action switch
            {
                BrowserActions.GoToUrl => await GoToUrlAsync(p).ConfigureAwait(false),
                BrowserActions.ClickElement => await ClickAsync(p).ConfigureAwait(false),
                BrowserActions.InputText => await InputTextAsync(p).ConfigureAwait(false),
                BrowserActions.ScrollDown or BrowserActions.ScrollUp => await ScrollAsync(p).ConfigureAwait(false),
                BrowserActions.Wait => await WaitAsync(p).ConfigureAwait(false),
                BrowserActions.WebSearch => await WebSearchAsync(ctx, p).ConfigureAwait(false),
                BrowserActions.ExtractContent => await ExtractAsync(ctx, p).ConfigureAwait(false),
                BrowserActions.OpenTab => await OpenTabAsync(p).ConfigureAwait(false),
                BrowserActions.SwitchTab => await SwitchTabAsync(p).ConfigureAwait(false),
                BrowserActions.CloseTab => await CloseTabAsync().ConfigureAwait(false),
                BrowserActions.SetTimeout => SetTimeout(p),
                BrowserActions.SetSearchEngine => SetSearchEngine(p),
                BrowserActions.SetHeadless => await SetHeadlessAsync(p).ConfigureAwait(false),
                _ => new(Error: $"unknown action: {p.Action}"),
            };
        }
        finally { _lock.Release(); }
    }

    private CdpPage Page => _page ?? throw new RuleGoException("browser not initialized");

    /// <summary>Refreshes the elements; a failure becomes the action's error result.</summary>
    private async Task<BrowserResult?> RefreshAsync()
    {
        try { await UpdateElementsAsync().ConfigureAwait(false); return null; }
        catch (Exception e) when (e is CdpException or OperationCanceledException or RuleGoException) { return new(Error: $"failed to update elements: {Reason(e)}"); }
    }

    private async Task<BrowserResult?> RefreshTabsAsync()
    {
        try
        {
            using var cts = Deadline();
            await UpdateTabsAsync(cts.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to update tab information: {Reason(e)}"); }
    }

    private async Task<Exception?> NavigateAsync(CdpPage page, string url)
    {
        try
        {
            using var cts = Deadline();
            await page.NavigateAsync(url, cts.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return e; }
    }

    private async Task<BrowserResult> GoToUrlAsync(BrowserParam p)
    {
        if (p.Url is not { } url) return new(Error: "url is required for 'go_to_url' action");
        if (await NavigateAsync(Page, url).ConfigureAwait(false) is { } e) return new(Error: $"failed to navigate to {url}: {Reason(e)}");
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully navigated to {url}\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private async Task<BrowserResult> ClickAsync(BrowserParam p)
    {
        if (p.Index is not { } index) return new(Error: "index is required for 'click_element' action");
        if (index >= _elements.Count) return new(Error: $"index {index} out of range");
        if (index < 0) throw new RuleGoException($"panic recovered in browser_use tool: runtime error: index out of range [{index}]");
        var element = _elements[index];
        try
        {
            using var cts = Deadline();
            await Page.WaitVisibleAsync(element.XPath, cts.Token).ConfigureAwait(false);
            await Page.ClickAsync(element.XPath, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to click element {index}: {Reason(e)}"); }
        await SleepAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully clicked element {index}\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private async Task SleepAsync(TimeSpan d)
    {
        try { await Task.Delay(d, _browser?.Lifetime ?? CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task<BrowserResult> InputTextAsync(BrowserParam p)
    {
        if (p.Text is not { } text) return new(Error: "text is required for 'input_text' action");
        if (p.Index is not { } index) return new(Error: "index is required for 'input_text' action");
        if (index < 0 || index >= _elements.Count) return new(Error: "index out of range");
        var element = _elements[index];
        try
        {
            using var cts = Deadline();
            await Page.EvaluateAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.InputTextScript, element.XPath, GoJson.Serialize(text)), cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to input text to element {index}: {Reason(e)}"); }
        if (text.EndsWith('\n'))
        {
            try
            {
                using var cts = Deadline();
                await Page.EvaluateAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.PressEnterScript, element.XPath), cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { }
            await SleepAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully input text '{text}' to element {index}\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private async Task<BrowserResult> ScrollAsync(BrowserParam p)
    {
        var direction = p.Action == BrowserActions.ScrollUp ? -1 : 1;
        var amount = p.ScrollAmount ?? 500;
        try
        {
            using var cts = Deadline();
            await Page.EvaluateAsync($"window.scrollBy(0, {direction * amount});", cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to scroll: {Reason(e)}"); }
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully scrolled {p.Action} {amount} pixels\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private async Task<BrowserResult> WaitAsync(BrowserParam p)
    {
        var seconds = Math.Min(p.Seconds ?? 3, 60);
        if (seconds > 0) await SleepAsync(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully waited for {seconds} seconds\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    /// <summary>Go url.QueryEscape: unreserved characters stay, spaces become '+', the rest %XX.</summary>
    public static string QueryEscape(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            if (b is (>= (byte)'a' and <= (byte)'z') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~') sb.Append((char)b);
            else if (b == ' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>The search page for a query: a template with %s, else baidu, bing or duckduckgo (anything else, google included, is baidu).</summary>
    public static (string Url, string Engine) SearchUrl(string searchEngine, string query)
    {
        var q = QueryEscape(query);
        if (searchEngine.Contains("%s", StringComparison.Ordinal))
        {
            var i = searchEngine.IndexOf("%s", StringComparison.Ordinal);
            return (searchEngine[..i] + q + searchEngine[(i + 2)..], "custom");
        }
        return searchEngine.ToLowerInvariant() switch
        {
            "bing" => ($"https://www.bing.com/search?q={q}", "bing"),
            "duckduckgo" => ($"https://duckduckgo.com/?q={q}", "duckduckgo"),
            _ => ($"https://www.baidu.com/s?wd={q}", "baidu"),
        };
    }

    private async Task<BrowserResult> WebSearchAsync(Context ctx, BrowserParam p)
    {
        if (p.Query is not { } query) return new(Error: "query is required for 'web_search' action");
        if (_config.SearchTool is { } search)
        {
            IReadOnlyList<WebSearchResult> results;
            try { results = await search.TextSearchAsync(ctx, query).ConfigureAwait(false); }
            catch (Exception se) when (se is not OperationCanceledException || !ctx.IsDone) { return new(Error: $"failed to search: {se.Message}"); }
            if (results.Count == 0) return new(Error: "search result is empty");
            var url = results[0].Url;
            if (await OpenPageAsync(url).ConfigureAwait(false) is { } openErr) return new(Error: $"failed to open new tab: {Reason(openErr)}");
            return await RefreshTabsAsync().ConfigureAwait(false) ?? await RefreshAsync().ConfigureAwait(false)
                ?? new("successfully search web and opened new tab: " + url + "\n\n" + await PageContextAsync().ConfigureAwait(false));
        }
        var (searchUrl, engine) = SearchUrl(_searchEngine, query);
        if (await NavigateAsync(Page, searchUrl).ConfigureAwait(false) is { } e) return new(Error: $"failed to navigate to search url {searchUrl}: {Reason(e)}");
        return await RefreshAsync().ConfigureAwait(false) ?? new($"successfully searched for '{query}' using {engine}\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    /// <summary>Opens a tab, navigates it and makes it current.</summary>
    private async Task<Exception?> OpenPageAsync(string url)
    {
        try
        {
            using var cts = Deadline();
            var page = await _browser!.NewPageAsync(cts.Token).ConfigureAwait(false);
            await page.NavigateAsync(url, cts.Token).ConfigureAwait(false);
            _page = page;
            return null;
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return e; }
    }

    private async Task<BrowserResult> ExtractAsync(Context ctx, BrowserParam p)
    {
        if (p.Goal is not { } goal) return new(Error: "goal is required for 'extract_content' action");
        string content;
        try
        {
            using var cts = Deadline();
            content = await Page.EvaluateStringAsync(BrowserScripts.ExtractMarkdownScript, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"extract content fail: {Reason(e)}"); }
        if (Utf8Text.ByteLen(content) > MaxContentLength) content = Utf8Text.Prefix(content, MaxContentLength) + "...(truncated)";
        if (_config.ExtractModel is not { } model) return new($"extract content (markdown):\n{content}");
        var prompt = BrowserScripts.ExtractContentPrompt.Replace("{goal}", goal, StringComparison.Ordinal).Replace("{page}", content, StringComparison.Ordinal);
        LlmMessage reply;
        try { reply = await model(ctx, [LlmMessage.User(prompt)]).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone) { return new(Error: $"generate extract content fail: {e.Message}"); }
        var text = $"{reply.Role}: {reply.Text}";
        if (reply.ReasoningContent is { Length: > 0 } r) text += "\nreasoning content:\n" + r;
        return new($"extract content: {text}");
    }

    private async Task<BrowserResult> OpenTabAsync(BrowserParam p)
    {
        if (p.Url is not { } url) return new(Error: "url is required for 'open_tab' action");
        if (await OpenPageAsync(url).ConfigureAwait(false) is { } e) return new(Error: $"failed to open new tab: {Reason(e)}");
        return await RefreshTabsAsync().ConfigureAwait(false) ?? await RefreshAsync().ConfigureAwait(false)
            ?? new($"successfully opened new tab {url}\n\nInteractive elements:\n{InteractiveElements()}");
    }

    private async Task<BrowserResult> SwitchTabAsync(BrowserParam p)
    {
        if (p.TabId is not { } tabId) return new(Error: "tabID is required for 'switch_tab' action");
        if (tabId < 0 || tabId >= _tabs.Count) return new(Error: $"tab ID {tabId} out of range");
        try
        {
            using var cts = Deadline();
            var page = await _browser!.AttachAsync(_tabs[tabId].TargetId, cts.Token).ConfigureAwait(false);
            await page.ActivateAsync(cts.Token).ConfigureAwait(false);
            _page = page;
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to switch tab: {Reason(e)}"); }
        _currentTabId = tabId;
        return await RefreshTabsAsync().ConfigureAwait(false) ?? await RefreshAsync().ConfigureAwait(false)
            ?? new($"successfully switched to tab {tabId}\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private async Task<BrowserResult> CloseTabAsync()
    {
        try
        {
            using var cts = Deadline();
            await Page.CloseAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to close tab: {Reason(e)}"); }
        if (_tabs.Count > 1)
        {
            if (await RefreshTabsAsync().ConfigureAwait(false) is { } failed) return failed;
            if (_tabs.Count > 0)
            {
                try
                {
                    using var cts = Deadline();
                    _page = await _browser!.AttachAsync(_tabs[0].TargetId, cts.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is CdpException or OperationCanceledException) { return new(Error: $"failed to update elements: {Reason(e)}"); }
                _currentTabId = _tabs[0].Id;
                if (await RefreshAsync().ConfigureAwait(false) is { } r) return r;
            }
        }
        return new($"successfully closed current tab\n\n{await PageContextAsync().ConfigureAwait(false)}");
    }

    private BrowserResult SetTimeout(BrowserParam p)
    {
        if (p.Timeout is not { } t) return new(Error: "timeout is required for 'set_timeout' action");
        if (t <= 0) return new(Error: "timeout must be greater than 0");
        var old = _timeout;
        _timeout = t;
        return new($"successfully set timeout from {old} to {t} seconds");
    }

    private static readonly HashSet<string> ValidEngines = ["google", "baidu", "bing", "duckduckgo"];

    private BrowserResult SetSearchEngine(BrowserParam p)
    {
        if (p.SearchEngine is not { } engine) return new(Error: "search_engine is required for 'set_search_engine' action");
        if (!ValidEngines.Contains(engine.ToLowerInvariant()) && !engine.Contains("%s", StringComparison.Ordinal))
            return new(Error: $"invalid search engine: {engine}. Valid options are: google, baidu, bing, duckduckgo, or a custom URL template with %s");
        var old = _searchEngine;
        _searchEngine = engine;
        return new($"successfully set search engine from '{old}' to '{engine}'");
    }

    private async Task<BrowserResult> SetHeadlessAsync(BrowserParam p)
    {
        if (p.Headless is not { } h) return new(Error: "headless is required for 'set_headless' action");
        var old = _headless;
        _headless = h;
        if (old == h) return new($"headless is already {Fmt(h)}, no change needed");
        _config.Headless = h;
        await SafeCleanupAsync().ConfigureAwait(false);
        return new($"successfully set headless from {Fmt(old)} to {Fmt(h)}. Browser will restart with new settings on next action.");
    }

    private static string Fmt(bool b) => b ? "true" : "false";

    private async Task<string> PageContextAsync()
    {
        string url = "", title = "";
        try
        {
            using var cts = Deadline();
            url = await Page.EvaluateStringAsync("document.location.toString()", cts.Token).ConfigureAwait(false);
            title = await Page.EvaluateStringAsync("document.title", cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CdpException or OperationCanceledException or RuleGoException) { }
        return $"URL: {url}\nTitle: {title}\n\nInteractive elements:\n{InteractiveElements()}";
    }

    private string InteractiveElements() => _elements.Count == 0 ? "(none)\n" : string.Concat(_elements.Select(e => $"[{e.Index}] {e.Description}\n"));

    /// <summary>The candidate elements, at most 500, with chromedp's full XPath and the attributes the descriptions use.</summary>
    private const string NodesScript = """
        (() => {
            const els = Array.from(document.querySelectorAll('a, button, input, select, textarea')).slice(0, 500);
            function xpath(n) {
                if (!n.parentNode) return n.localName || '';
                let i = 0, found = false;
                for (const c of n.parentNode.childNodes) {
                    if ((c.localName || '') === (n.localName || '')) i++;
                    if (c === n) { found = true; break; }
                }
                const svg = n.namespaceURI === 'http://www.w3.org/2000/svg';
                const name = svg ? "*[local-name()='" + n.localName + "']" : n.localName;
                return xpath(n.parentNode) + '/' + name + (found ? '[' + i + ']' : '');
            }
            const attr = (el, k) => el.getAttribute(k) || '';
            return els.map(el => ({
                name: el.nodeName, xpath: xpath(el), href: attr(el, 'href'), textContent: attr(el, 'textContent'), value: attr(el, 'value'),
                type: attr(el, 'type'), placeholder: attr(el, 'placeholder'), nameAttr: attr(el, 'name'),
            }));
        })()
        """;

    /// <summary>
    /// Finds the visible interactive elements (Go updateElements), at most 100. While the page loads it waits for a first one. A
    /// loaded page without any gets 3 more seconds, as scripts often add them late; Go waits for the whole timeout and fails.
    /// </summary>
    private async Task UpdateElementsAsync()
    {
        using var cts = Deadline();
        var ct = cts.Token;
        JsonArray nodes;
        var quiet = 0;
        while ((nodes = await Page.EvaluateAsync(NodesScript, ct).ConfigureAwait(false) as JsonArray ?? []).Count == 0 && quiet < 30)
        {
            if (await Page.IsLoadedAsync(ct).ConfigureAwait(false)) quiet++;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        if (nodes.Count > MaxNodes) nodes = [.. nodes.Take(MaxNodes).Select(n => n?.DeepClone())];
        var list = nodes.OfType<JsonObject>().ToList();
        string S(JsonObject n, string k) => n[k]?.GetValue<string>() ?? "";
        var xpaths = list.Select(n => S(n, "xpath")).ToList();
        var visible = await Page.EvaluateAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.VisibleIndicesScript, GoJson.Serialize(xpaths), MaxElements), ct).ConfigureAwait(false);
        var elements = new List<ElementInfo>();
        foreach (var idx in (visible as JsonArray ?? []).Select(v => v?.GetValue<int>() ?? -1))
        {
            if (idx < 0 || idx >= list.Count) continue;
            var node = list[idx];
            var name = S(node, "name");
            var text = "";
            if (name is "A" or "BUTTON")
            {
                try { text = await Page.EvaluateStringAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.InnerTextScript, xpaths[idx]), ct).ConfigureAwait(false); }
                catch (CdpException) { }
                if (Utf8Text.ByteLen(text) > 50) text = Utf8Text.Prefix(text, 50) + "...";
                text = text.Replace("\n", " ", StringComparison.Ordinal);
            }
            var description = name switch
            {
                "A" => $"Link: {text} (href={S(node, "href")})",
                "BUTTON" => $"Button: {(text.Length > 0 ? text : S(node, "textContent") is { Length: > 0 } tc ? tc : S(node, "value"))}",
                "INPUT" => InputDescription(node),
                "SELECT" => $"Select Dropdown: {S(node, "nameAttr")} Options: [{string.Join(", ", await SelectOptionsAsync(xpaths[idx], ct).ConfigureAwait(false))}]",
                "TEXTAREA" => $"TextArea: {S(node, "placeholder")}",
                _ => "",
            };
            elements.Add(new(elements.Count, description, name, xpaths[idx]));
        }
        _elements = elements;

        static string InputDescription(JsonObject n)
        {
            var d = $"Input({n["type"]?.GetValue<string>()})";
            if (n["value"]?.GetValue<string>() is { Length: > 0 } v) d += $" value='{v}'";
            if (n["placeholder"]?.GetValue<string>() is { Length: > 0 } ph) d += $" placeholder='{ph}'";
            return d;
        }
    }

    private async Task<List<string>> SelectOptionsAsync(string xpath, CancellationToken ct)
    {
        List<string> options;
        try
        {
            options = [.. (await Page.EvaluateAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.SelectOptionsScript, xpath), ct).ConfigureAwait(false) as JsonArray ?? [])
                .Select(o => o?.GetValue<string>() ?? "")];
        }
        catch (CdpException) { options = []; }
        if (options.Count > 10) options = [.. options.Take(10), $"... ({options.Count - 10} more)"];
        return options;
    }

    /// <summary>URL, title, scroll position, tabs, elements (marked on the page) and a screenshot (Go GetCurrentState).</summary>
    public async Task<BrowserState> GetCurrentStateAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_page is null || _browser is null || _browser.IsClosed) throw new RuleGoException("browser not initialized");
            using var cts = Deadline();
            var ct = cts.Token;
            string url, title;
            try
            {
                url = await _page.EvaluateStringAsync("document.location.toString()", ct).ConfigureAwait(false);
                title = await _page.EvaluateStringAsync("document.title", ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to get url info: {Reason(e)}", e); }
            double scrollHeight, clientHeight, scrollTop;
            try
            {
                var s = await _page.EvaluateAsync(BrowserScripts.ScrollInfoScript, ct).ConfigureAwait(false) as JsonObject ?? [];
                double D(string k) => s[k]?.GetValue<double>() ?? 0;
                (scrollHeight, clientHeight, scrollTop) = (D("scrollHeight"), D("clientHeight"), D("scrollTop"));
            }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to get scroll info: {Reason(e)}", e); }
            try { await UpdateElementsAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to update elements: {Reason(e)}", e); }
            try { await UpdateTabsAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to update tab information: {Reason(e)}", e); }
            var marks = string.Concat(_elements.Select(e => $"{{xpath: \"{e.XPath}\", index: {e.Index}}},"));
            try { await _page.EvaluateAsync(string.Format(CultureInfo.InvariantCulture, BrowserScripts.MarkElementsScript, marks), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to add element markers: {Reason(e)}", e); }
            byte[] shot;
            try { shot = await _page.ScreenshotAsync(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is CdpException or OperationCanceledException) { throw new RuleGoException($"failed to capture screenshot: {Reason(e)}", e); }
            return new(url, title, [.. _tabs], InteractiveElements(), new((int)scrollTop, (int)(scrollHeight - clientHeight - scrollTop), (int)scrollHeight),
                (int)clientHeight, Convert.ToBase64String(shot));
        }
        finally { _lock.Release(); }
    }

    private async Task SafeCleanupAsync()
    {
        var b = _browser;
        _browser = null;
        _page = null;
        _elements = [];
        _tabs = [];
        _initialized = false;
        if (b is not null) await b.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the browser; the next call starts a new one.</summary>
    public async Task CleanupAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try { await SafeCleanupAsync().ConfigureAwait(false); }
        finally { _lock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync().ConfigureAwait(false);
        _lock.Dispose();
    }
}

/// <summary>
/// browser_use as registered (Go browserUseTool): resolves the profile directory, refuses cancelled calls, and after a failed call
/// replaces a browser that no longer answers.
/// </summary>
public sealed class BrowserUseTool : IInvokableTool, IAsyncDisposable
{
    public const string ToolName = BrowserTool.ToolName;
    private readonly BrowserUseConfig _config;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private BrowserTool _tool;

    public BrowserUseTool(BrowserUseConfig config)
    {
        _config = config.Clone();
        if (_config.UserDataDir.Length > 0)
        {
            string dir;
            try { dir = Path.GetFullPath(_config.UserDataDir); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new RuleGoException($"解析用户数据目录路径失败: {e.Message}", e); }
            try { Directory.CreateDirectory(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"创建用户数据目录失败: {e.Message}", e); }
            _config.Logger?.Debug($"[browseruse] UserDataDir 解析为: {dir}");
            _config.UserDataDir = dir;
        }
        _tool = new BrowserTool(_config);
    }

    public BrowserTool Inner => _tool;
    public ToolInfo Info(Context ctx) => _tool.Info(ctx);

    public async Task<string> InvokeAsync(Context ctx, string arguments)
    {
        if (ctx.IsDone) throw new RuleGoException($"context 已取消: {ctx.Err?.Message}");
        try { return await _tool.InvokeAsync(ctx, arguments).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ctx.IsDone)
        {
            try { await ReinitializeIfNeededAsync().ConfigureAwait(false); }
            catch (RuleGoException re) { _config.Logger?.Debug(re.Message); }
            if (e is RuleGoException) throw;
            throw new RuleGoException($"panic recovered in browser_use wrapper: {e.Message}", e);
        }
    }

    private async Task<bool> AnswersAsync()
    {
        try { await _tool.GetCurrentStateAsync().ConfigureAwait(false); return true; }
        catch (Exception e) when (e is RuleGoException or CdpException or OperationCanceledException) { return false; }
    }

    private async Task ReinitializeIfNeededAsync()
    {
        if (await AnswersAsync().ConfigureAwait(false)) return;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await AnswersAsync().ConfigureAwait(false)) return;
            _config.Logger?.Debug("[browseruse] 重新初始化浏览器...");
            await _tool.DisposeAsync().ConfigureAwait(false);
            var cfg = _config.Clone();
            cfg.SearchEngine = "";
            cfg.Timeout = 0;
            _tool = new BrowserTool(cfg);
        }
        finally { _lock.Release(); }
    }

    public Task<BrowserState> GetCurrentStateAsync() => _tool.GetCurrentStateAsync();
    public Task<BrowserResult> ExecuteAsync(Context ctx, BrowserParam p) => _tool.ExecuteAsync(ctx, p);
    public Task CleanupAsync() => _tool.CleanupAsync();

    public async ValueTask DisposeAsync()
    {
        await _tool.DisposeAsync().ConfigureAwait(false);
        _lock.Dispose();
    }

    /// <summary>Parses an action name the way Go does (as a JSON string body).</summary>
    public static string ParseAction(string action)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + action + "\"") ?? ""; }
        catch (JsonException e) { throw new RuleGoException($"解析操作失败: {e.Message}", e); }
    }

    /// <summary>Registers browser_use as a definition whose factory builds a tool from the agent's tool config.</summary>
    public static void RegisterDefault() => ToolRegistry.Default.RegisterDef(new ToolDefinition
    {
        Name = ToolName,
        Desc = "浏览器自动化工具 - 使用 Chrome/Chromium 进行网页导航、元素交互、内容提取和标签页管理。注意：此工具会启动真实浏览器，仅用于网页操作。图片识别/分析请直接使用大模型的多模态能力，不要调用此工具。支持操作: go_to_url, click_element, input_text, scroll_down/up, wait, extract_content, open_tab, switch_tab, close_tab",
        Config = new BrowserUseConfig(),
        Factory = m =>
        {
            var cfg = new BrowserUseConfig();
            Maps.Decode(m, cfg);
            return new BrowserUseTool(cfg);
        },
    });
}

/// <summary>Where Chrome or Chromium is usually installed, then the PATH (Go findChromePath).</summary>
public static class ChromeFinder
{
    public static string Find()
    {
        string[] paths;
        if (OperatingSystem.IsWindows())
            paths = [
                Environment.GetEnvironmentVariable("ProgramFiles") + @"\Google\Chrome\Application\chrome.exe",
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") + @"\Google\Chrome\Application\chrome.exe",
                Environment.GetEnvironmentVariable("LocalAppData") + @"\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", @"AppData\Local\Google\Chrome\Application\chrome.exe"),
            ];
        else if (OperatingSystem.IsMacOS())
            paths = [
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/Applications/Google Chrome Canary.app/Contents/MacOS/Google Chrome Canary",
                "/Applications/Chromium.app/Contents/MacOS/Chromium", "/usr/bin/google-chrome-stable", "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser",
            ];
        else paths = ["/usr/bin/google-chrome-stable", "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium"];
        foreach (var p in paths) if (File.Exists(p)) return p;
        string[] names = OperatingSystem.IsWindows() ? ["chrome.exe"] : ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "chrome"];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var n in names)
            foreach (var d in dirs)
                if (Path.Combine(d, n) is var full && File.Exists(full)) return full;
        return "";
    }
}
