using Microsoft.AspNetCore.Http;
using RuleGo.AI.Tools.Browser;
namespace RuleGo.AI.Tests;

public sealed class BrowserTests
{
    private const string Home = """
        <!DOCTYPE html><html><head><title>Home</title></head><body>
        <h1>Welcome</h1><p>Some <b>bold</b> text.</p>
        <a href="/next">Next page</a>
        <input type="text" id="q" placeholder="search here">
        <select name="color"><option value="r">Red</option><option value="g">Green</option></select>
        <button onclick="document.title='clicked'">Press</button>
        <a href="/hidden" style="display:none">Hidden</a>
        <div style="height:3000px"></div>
        </body></html>
        """;

    private static Task<FakeServer> Site() => FakeServer.StartAsync(async (http, _) =>
    {
        http.Response.ContentType = "text/html";
        if (http.Request.Path == "/slow")
        {
            await http.Response.WriteAsync("<!DOCTYPE html><title>Slow</title><p>loading</p>" + new string(' ', 4096));
            await http.Response.Body.FlushAsync();
            await Task.Delay(5000);
        }
        await http.Response.WriteAsync(http.Request.Path.Value switch
        {
            "/next" => "<!DOCTYPE html><html><head><title>Next</title></head><body><h2>Second</h2><a href=\"/\">Back</a></body></html>",
            "/plain" => "<!DOCTYPE html><title>Plain</title><h1>Only text</h1>",
            "/late" => "<!DOCTYPE html><title>Late</title><script>onload = () => setTimeout(() => document.body.innerHTML = '<a href=/>Late link</a>', 1500)</script><body></body>",
            "/redirect" => "<!DOCTYPE html><title>Redirect</title><p>one moment</p><script>onload = () => setTimeout(() => location = '/slow', 500)</script>",
            "/slow" => "<a href=/>Slow link</a>",
            _ => Home,
        });
    });

    private static string? Chrome() => ChromeFinder.Find() is { Length: > 0 } p ? p : null;

    private static BrowserUseTool NewTool() => new(new BrowserUseConfig
    {
        // Where the D-Bus session has no secret service, Chromium's keyring lookup blocks the first navigation for D-Bus's 25s timeout.
        // Go's tool passes no password-store flag either, so the test sets it the way a user would, through chromiumFlags.
        Headless = true, Timeout = 20, ChromiumFlags = new Dict { ["no-sandbox"] = true, ["disable-gpu"] = true, ["password-store"] = "basic" },
    });

    private static async Task<JsonNode> Act(BrowserUseTool t, string json) => JsonNode.Parse(await t.InvokeAsync(Context.Background, json))!;

    private static string Out(JsonNode r) => r["output"]?.GetValue<string>() ?? throw new Xunit.Sdk.XunitException("error: " + r["error"]);

    [Fact]
    public async Task Browser_NavigatesListsClicksTypesAndExtracts()
    {
        Assert.SkipWhen(Chrome() is null, "no Chrome/Chromium installed");
        await using var site = await Site();
        await using var t = NewTool();
        var nav = Out(await Act(t, $"{{\"action\":\"go_to_url\",\"url\":\"{site.Url}/\"}}"));
        Assert.Contains($"successfully navigated to {site.Url}/", nav);
        Assert.Contains("Title: Home", nav);
        Assert.Contains("[0] Link: Next page (href=/next)", nav);
        Assert.Contains("[1] Input(text) placeholder='search here'", nav);
        Assert.Contains("[2] Select Dropdown: color Options: [Red (value=r), Green (value=g)]", nav);
        Assert.Contains("[3] Button: Press", nav);
        Assert.DoesNotContain("Hidden", nav);

        var typed = Out(await Act(t, "{\"action\":\"input_text\",\"index\":1,\"text\":\"hello\"}"));
        Assert.Contains("successfully input text 'hello' to element 1", typed);
        // As in Go, element descriptions show the value attribute, which typing leaves alone.
        Assert.Contains("[1] Input(text) placeholder='search here'", typed);
        Out(await Act(t, "{\"action\":\"input_text\",\"index\":2,\"text\":\"Green\"}"));

        var extract = Out(await Act(t, "{\"action\":\"extract_content\",\"goal\":\"all\"}"));
        Assert.StartsWith("extract content (markdown):\n", extract);
        Assert.Contains("# Welcome", extract);
        Assert.Contains("**bold**", extract);
        Assert.Contains("[Next page](/next)", extract);

        Assert.Contains("successfully scrolled scroll_down 300 pixels", Out(await Act(t, "{\"action\":\"scroll_down\",\"scroll_amount\":300}")));
        var state = await t.GetCurrentStateAsync();
        Assert.Equal(300, state.ScrollInfo.PixelsAbove);
        Assert.NotEmpty(Convert.FromBase64String(state.Screenshot));
        Assert.Equal("Home", state.Title);

        var clicked = Out(await Act(t, "{\"action\":\"click_element\",\"index\":0}"));
        Assert.Contains("successfully clicked element 0", clicked);
        Assert.Contains("Title: Next", clicked);
        Assert.Contains("[0] Link: Back (href=/)", clicked);
    }

    /// <summary>A page without a link, button or input answers soon instead of failing at the timeout (20s here), as it does in Go.</summary>
    [Fact]
    public async Task Browser_PageWithoutInteractiveElements()
    {
        Assert.SkipWhen(Chrome() is null, "no Chrome/Chromium installed");
        await using var site = await Site();
        await using var t = NewTool();
        Out(await Act(t, $"{{\"action\":\"go_to_url\",\"url\":\"{site.Url}/\"}}"));
        var time = System.Diagnostics.Stopwatch.StartNew();
        var nav = Out(await Act(t, $"{{\"action\":\"go_to_url\",\"url\":\"{site.Url}/plain\"}}"));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"took {time.Elapsed}");
        Assert.EndsWith("Title: Plain\n\nInteractive elements:\n(none)\n", nav);
        Assert.Equal("extract content (markdown):\n# Only text", Out(await Act(t, "{\"action\":\"extract_content\",\"goal\":\"all\"}")).TrimEnd());
        // The elements of the page before it are gone too.
        Assert.Equal("index 0 out of range", (await Act(t, "{\"action\":\"click_element\",\"index\":0}"))["error"]!.GetValue<string>());
    }

    /// <summary>Elements that a script adds after the load, or that a slow page brings last, are still waited for.</summary>
    [Theory]
    [InlineData("/late", "[0] Link: Late link (href=/)")]
    [InlineData("/redirect", "[0] Link: Slow link (href=/)")]
    public async Task Browser_WaitsForLateElements(string path, string element)
    {
        Assert.SkipWhen(Chrome() is null, "no Chrome/Chromium installed");
        await using var site = await Site();
        await using var t = NewTool();
        Assert.Contains(element, Out(await Act(t, $"{{\"action\":\"go_to_url\",\"url\":\"{site.Url}{path}\"}}")));
    }

    [Fact]
    public async Task Browser_Tabs()
    {
        Assert.SkipWhen(Chrome() is null, "no Chrome/Chromium installed");
        await using var site = await Site();
        await using var t = NewTool();
        Out(await Act(t, $"{{\"action\":\"go_to_url\",\"url\":\"{site.Url}/\"}}"));
        var opened = Out(await Act(t, $"{{\"action\":\"open_tab\",\"url\":\"{site.Url}/next\"}}"));
        Assert.StartsWith($"successfully opened new tab {site.Url}/next\n\nInteractive elements:\n[0] Link: Back", opened);
        var state = await t.GetCurrentStateAsync();
        Assert.Equal(2, state.Tabs.Count);
        var home = state.Tabs.ToList().FindIndex(x => x.Title == "Home");
        var switched = Out(await Act(t, $"{{\"action\":\"switch_tab\",\"tab_id\":{home}}}"));
        Assert.Contains("Title: Home", switched);
        Assert.Contains("successfully closed current tab", Out(await Act(t, "{\"action\":\"close_tab\"}")));
        Assert.Contains("tab ID 9 out of range", (await Act(t, "{\"action\":\"switch_tab\",\"tab_id\":9}"))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Browser_ArgumentErrorsAndSettings_AreResults()
    {
        Assert.SkipWhen(Chrome() is null, "no Chrome/Chromium installed");
        await using var t = NewTool();
        string Err(JsonNode r) => r["error"]!.GetValue<string>();
        Assert.Equal("url is required for 'go_to_url' action", Err(await Act(t, "{\"action\":\"go_to_url\"}")));
        Assert.Equal("index 5 out of range", Err(await Act(t, "{\"action\":\"click_element\",\"index\":5}")));
        Assert.Equal("unknown action: fly", Err(await Act(t, "{\"action\":\"fly\"}")));
        Assert.Equal("successfully set timeout from 20 to 5 seconds", Out(await Act(t, "{\"action\":\"set_timeout\",\"timeout\":5}")));
        Assert.Equal("timeout must be greater than 0", Err(await Act(t, "{\"action\":\"set_timeout\",\"timeout\":0}")));
        Assert.Equal("successfully set search engine from '' to 'bing'", Out(await Act(t, "{\"action\":\"set_search_engine\",\"search_engine\":\"bing\"}")));
        Assert.StartsWith("invalid search engine: yahoo.", Err(await Act(t, "{\"action\":\"set_search_engine\",\"search_engine\":\"yahoo\"}")));
        Assert.Equal("headless is already true, no change needed", Out(await Act(t, "{\"action\":\"set_headless\",\"headless\":true}")));
    }

    [Fact]
    public void Browser_SearchUrlsAndEscaping()
    {
        Assert.Equal("a+b%2Bc%E4%BD%A0~-_.", BrowserTool.QueryEscape("a b+c你~-_."));
        Assert.Equal(("https://www.baidu.com/s?wd=x+y", "baidu"), BrowserTool.SearchUrl("", "x y"));
        Assert.Equal(("https://www.baidu.com/s?wd=x", "baidu"), BrowserTool.SearchUrl("google", "x"));
        Assert.Equal(("https://www.bing.com/search?q=x", "bing"), BrowserTool.SearchUrl("Bing", "x"));
        Assert.Equal(("https://duckduckgo.com/?q=x", "duckduckgo"), BrowserTool.SearchUrl("duckduckgo", "x"));
        Assert.Equal(("https://s.example/?k=x&r=1", "custom"), BrowserTool.SearchUrl("https://s.example/?k=%s&r=1", "x"));
    }

    [Fact]
    public void Browser_FlagsAndParams()
    {
        var t = new BrowserTool(new BrowserUseConfig { Headless = true, DisableSecurity = true, ExtraChromiumArgs = ["disable-gpu"], ChromiumFlags = new Dict { ["lang"] = "en", ["mute-audio"] = false }, ProxyServer = "http://p:1" });
        var args = CdpBrowser.Arguments(t.Flags());
        Assert.Equal(["--no-first-run", "--no-default-browser-check", "--headless", "--hide-scrollbars", "--disable-web-security", "--allow-running-insecure-content", "--disable-gpu", "--lang=en", "--proxy-server=http://p:1"], args);
        var p = BrowserParam.Parse("{\"action\":\"click_element\",\"index\":3,\"headless\":false,\"url\":7}");
        Assert.Equal(("click_element", 3, false, (string?)null), (p.Action, p.Index, p.Headless, p.Url));
        Assert.Equal("", BrowserParam.Parse("not json").Action);
        Assert.Equal("go_to_url", BrowserUseTool.ParseAction("go_to_url"));
        Assert.Equal(BrowserTool.ToolName, t.Info(Context.Background).Name);
    }
}
