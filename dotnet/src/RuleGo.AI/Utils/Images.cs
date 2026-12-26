using System.Text.RegularExpressions;
namespace RuleGo.AI.Utils;

/// <summary>
/// Image references in messages: data URLs, http(s) URLs and local files (Go: utils/image).
/// Deliberate difference: images are passed on as they are; Go scales them down to 1024px and re-encodes, which needs an image codec .NET does not ship.
/// </summary>
public static class Images
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"];

    /// <summary>Where <see cref="SaveBase64"/> writes; empty means "&lt;temp&gt;/images".</summary>
    public static string MediaRootDir { get; set => field = value.Length == 0 ? "" : Path.GetFullPath(value); } = "";

    public static bool IsBase64Image(string s) => s.StartsWith("data:image/", StringComparison.Ordinal);
    public static bool IsExternalUrl(string s) => s.StartsWith("http://", StringComparison.Ordinal) || s.StartsWith("https://", StringComparison.Ordinal);

    /// <summary>A path (optionally file://) with an image extension.</summary>
    public static bool IsLocalFilePath(string s)
    {
        if (IsExternalUrl(s) || s.StartsWith("data:", StringComparison.Ordinal)) return false;
        var path = s.StartsWith("file://", StringComparison.Ordinal) ? s[7..] : s;
        return Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());
    }

    /// <summary>The MIME type and base64 payload of a data:image URL, or empty strings.</summary>
    public static (string MimeType, string Base64Data) ParseBase64Image(string s)
    {
        if (!IsBase64Image(s)) return ("", "");
        var comma = s.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0) return ("", "");
        var semi = s.AsSpan(0, comma).IndexOf(';');
        return semi < 0 ? ("", "") : (s[5..semi], s[(comma + 1)..]);
    }

    private static string MimeOfExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "image/png",
    };

    private static string DataUrl(string mime, byte[] data) => $"data:{mime};base64,{Convert.ToBase64String(data)}";

    /// <summary>A local image file as a data URL.</summary>
    public static string LoadLocalImage(string path)
    {
        if (path.StartsWith("file://", StringComparison.Ordinal)) path = path[7..];
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"failed to read image file: {e.Message}", e); }
        return DataUrl(MimeOfExtension(path), data);
    }

    /// <summary>A downloaded image as a data URL.</summary>
    public static async Task<string> LoadImageFromUrlAsync(string url, CancellationToken ct = default)
    {
        HttpResponseMessage resp;
        try { resp = await Http.GetAsync(new Uri(url), ct).ConfigureAwait(false); }
        catch (HttpRequestException e) { throw new RuleGoException($"failed to download image: {e.Message}", e); }
        using (resp)
        {
            if (resp.StatusCode != System.Net.HttpStatusCode.OK) throw new RuleGoException($"failed to download image: status code {(int)resp.StatusCode}");
            var data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var mime = resp.Content.Headers.ContentType?.MediaType;
            return DataUrl(string.IsNullOrEmpty(mime) ? "image/png" : mime, data);
        }
    }

    /// <summary>Writes a data:image URL to "&lt;root&gt;/&lt;agent or default&gt;/&lt;yyyy-MM-dd&gt;/image_&lt;ns&gt;.&lt;ext&gt;" and returns the path.</summary>
    public static string SaveBase64(string dataUrl, string agentId = "")
    {
        var (mime, b64) = ParseBase64Image(dataUrl);
        if (mime.Length == 0 || b64.Length == 0) throw new RuleGoException("invalid base64 image format");
        byte[] data;
        try { data = Convert.FromBase64String(b64); }
        catch (FormatException e) { throw new RuleGoException($"failed to decode base64 data: {e.Message}", e); }
        var ext = mime switch { "image/jpeg" or "image/jpg" => ".jpg", "image/gif" => ".gif", "image/webp" => ".webp", "image/bmp" => ".bmp", _ => ".png" };
        var root = MediaRootDir.Length > 0 ? MediaRootDir : Path.Combine(Path.GetTempPath(), "images");
        var dir = Path.Combine(root, agentId.Length > 0 ? agentId : "default", DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        try
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"image_{DateTime.UtcNow.Ticks * 100}{ext}");
            File.WriteAllBytes(file, data);
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RuleGoException($"failed to write image data: {e.Message}", e); }
    }
}

/// <summary>
/// Images a tool returned during one run, kept out of the tool's text: the text carries a "[图片引用:img-N]" marker line and the
/// model wrapper puts the images back as a user message (Go: utils/imgsink).
/// </summary>
public sealed partial class ImageSink
{
    [GeneratedRegex(@"^\[图片引用:(img-\d+)\]$", RegexOptions.Multiline)]
    private static partial Regex MarkerLine();

    private static readonly ContextKey<ImageSink> Key = new("imgsink");
    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<string>> _images = [];
    private int _next;

    public static Context With(Context ctx, ImageSink s) => Key.With(ctx, s);
    public static ImageSink? Of(Context ctx) => Key.Get(ctx);
    public static string Marker(string reference) => "[图片引用:" + reference + "]";

    public string Add(params IEnumerable<string> dataUrls)
    {
        lock (_lock)
        {
            var reference = $"img-{++_next}";
            if (!_images.TryGetValue(reference, out var list)) _images[reference] = list = [];
            list.AddRange(dataUrls);
            return reference;
        }
    }

    public List<string>? Resolve(string reference)
    {
        lock (_lock) return _images.TryGetValue(reference, out var l) ? [.. l] : null;
    }

    public static bool HasMarker(string text) => MarkerLine().IsMatch(text);
    /// <summary>The text with its marker lines emptied. A marker means nothing outside the run that wrote it.</summary>
    public static string WithoutMarkers(string text) => MarkerLine().Replace(text, "");
    /// <summary>The images the text's markers stand for; unknown references give none.</summary>
    public List<string> ImagesIn(string text) => [.. MarkerLine().Matches(text).SelectMany(m => Resolve(m.Groups[1].Value) ?? [])];
}
