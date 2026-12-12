using RuleGo.AI.Settings;
using RuleGo.AI.Llm;
using RuleGo.Components;
namespace RuleGo.AI.Action;

public sealed class GenerateImageConfiguration
{
    [Field("API URL", "Image generation API base URL. Supports OpenAI-compatible endpoints", Required = true)] public string Url { get; set; } = "";
    [Field("API Key", "API key for authentication", Required = true)] public string Key { get; set; } = "";
    [Field("Model", "Model name, e.g. dall-e-3", Required = true)] public string Model { get; set; } = "";
    [Field("Prompt", "Image generation prompt. Supports ${} placeholder variables", Required = true)] public string Prompt { get; set; } = "";
    [Field("Number of Images", "Number of images to generate. Default is 1")] public int N { get; set; }
    [Field("Response Format", "Response format: url or b64_json. Default is url"), JsonName("response_format")] public string ResponseFormat { get; set; } = "";
    [Field("Quality", "Image quality: hd or standard. Default is standard")] public string Quality { get; set; } = "";
    [Field("Size", "Image size, e.g. 256x256, 512x512, 1024x1024, 1792x1024, 1024x1792")] public string Size { get; set; } = "";
    [Field("Style", "Image style: vivid or natural. Default is vivid")] public string Style { get; set; } = "";
}

/// <summary>ai/createImage: generates images from a prompt; the data becomes the list of URLs or base64 strings.</summary>
public sealed class GenerateImageNode : NodeBase, IDesc
{
    private OpenAiClient _client = null!;
    private Template _prompt = null!;

    public GenerateImageConfiguration Config { get; } = new()
    {
        Url = AiConstants.ProviderGiteeAI, Model = "dall-e-3", Prompt = "A futuristic cityscape at sunset", N = 1, ResponseFormat = "url",
        Quality = "standard", Size = "1024x1024", Style = "vivid",
    };
    public override string Type => "ai/createImage";
    public override INode New() => new GenerateImageNode();
    public string Desc => "Generate images using an AI model via image generation API. Supports configurable prompt, size, quality, and style. Routes image URLs or base64 data to Success/Failure chain.";

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        Config.Url = Config.Url.Trim();
        if (Config.Url.Length == 0) throw new RuleGoException("URL is missing");
        Config.Prompt = Config.Prompt.Trim();
        _prompt = Template.Create(Config.Prompt);
        if (Config.N == 0) Config.N = 1;
        static string Or(string v, string d) => v.Trim() is { Length: > 0 } t ? t : d;
        Config.ResponseFormat = Or(Config.ResponseFormat, "url");
        Config.Quality = Or(Config.Quality, "standard");
        Config.Size = Or(Config.Size, "1024x1024");
        Config.Style = Or(Config.Style, "vivid");
        Config.Key = Config.Key.Trim();
        _client = new OpenAiClient(Config.Url, Config.Key) { MaxRetries = 0 };
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        var prompt = _prompt.HasVar ? _prompt.ExecuteAsString(NodeUtils.GetEnvAndMetadata(ctx, msg)) : Config.Prompt;
        List<(string Url, string B64Json)> images;
        try
        {
            images = await _client.CreateImageAsync(new ImageRequest
            {
                Model = Config.Model, Prompt = prompt, N = Config.N, ResponseFormat = Config.ResponseFormat, Quality = Config.Quality,
                Size = Config.Size, Style = Config.Style,
            }, ctx.Context.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RuleGoException or HttpRequestException or JsonException or OperationCanceledException)
        {
            await ctx.TellFailure(msg, e);
            return;
        }
        var list = images.Select(i => Config.ResponseFormat == "b64_json" ? i.B64Json : i.Url).ToList();
        msg.SetData(list.Count == 0 ? "null" : Str.ToString(list));
        await ctx.TellSuccess(msg);
    }
}
