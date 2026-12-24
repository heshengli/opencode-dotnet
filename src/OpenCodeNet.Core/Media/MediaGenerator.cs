using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Core.Media;

/// <summary>内联媒体资产（base64 + MIME），对齐 origin/dev Media.base64 / Media.image。</summary>
public sealed record MediaAsset(string DataBase64, string Mime)
{
    public byte[] Bytes => Convert.FromBase64String(DataBase64);
}

/// <summary>一次媒体生成请求（对齐 origin/dev Generate.ImageRequest / VideoInput）。</summary>
public sealed record MediaGenerateRequest(
    MediaModelRef Model,
    string Prompt,
    MediaKind Kind,
    IReadOnlyList<MediaAsset>? Images = null,
    IReadOnlyList<MediaAsset>? References = null,
    string? Aspect = null,
    string? Resolution = null,
    int? Duration = null,
    bool? Sound = null,
    MediaAsset? Start = null,
    MediaAsset? End = null);

/// <summary>媒体生成结果（对齐 origin/dev Generate.ImageResult / VideoFile 列表）。</summary>
public sealed record MediaGenerateResult(
    IReadOnlyList<MediaAsset> Outputs,
    IReadOnlyList<string>? Warnings = null);

/// <summary>媒体生成提供器抽象。工具层通过它调用外部媒体模型 API，便于测试注入。</summary>
public interface IMediaGenerator
{
    Task<MediaGenerateResult> GenerateAsync(MediaGenerateRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// OpenAI 兼容媒体生成提供器：图片调用 /images/generations，视频调用 /videos/generations
/// （若返回 job/status 则轮询 /videos/{id} 直到完成）。支持 data URL 与 URL 结果物化。
/// </summary>
public sealed class OpenAiCompatibleMediaGenerator : IMediaGenerator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly HttpClient _http;
    private readonly TimeSpan _pollInterval;
    private readonly int _maxPolls;

    public OpenAiCompatibleMediaGenerator(
        string baseUrl,
        string? apiKey = null,
        HttpClient? http = null,
        TimeSpan? pollInterval = null,
        int maxPolls = 120)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _http = http ?? Http;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        _maxPolls = maxPolls;
    }

    public static OpenAiCompatibleMediaGenerator FromWorkspace(string workspace, HttpClient? http = null)
    {
        OpenCodeNetConfig config;
        try { config = ConfigLoader.Load(workspace); }
        catch { config = new OpenCodeNetConfig(); }
        var baseUrl = config.BaseUrl ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
        var keyEnv = config.ApiKeyEnv ?? "OPENAI_API_KEY";
        return new OpenAiCompatibleMediaGenerator(baseUrl, Environment.GetEnvironmentVariable(keyEnv), http);
    }

    public async Task<MediaGenerateResult> GenerateAsync(MediaGenerateRequest request, CancellationToken cancellationToken)
    {
        return request.Kind == MediaKind.Image
            ? await GenerateImageAsync(request, cancellationToken).ConfigureAwait(false)
            : await GenerateVideoAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaGenerateResult> GenerateImageAsync(MediaGenerateRequest request, CancellationToken ct)
    {
        var doc = new System.Text.Json.Nodes.JsonObject
        {
            ["model"] = request.Model.Id,
            ["prompt"] = request.Prompt,
            ["n"] = 1,
        };
        if (request.Aspect is not null) doc["aspect_ratio"] = request.Aspect;
        if (request.Resolution is not null) doc["size"] = request.Resolution;
        if (request.Images is { Count: > 0 })
        {
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var img in request.Images)
                arr.Add($"data:{img.Mime};base64,{img.DataBase64}");
            doc["image"] = arr.Count == 1 ? arr[0] : arr;
        }
        using var res = await SendAsync(HttpMethod.Post, $"{_baseUrl}/images/generations", doc, ct).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = parsed.RootElement;
        var outputs = new List<MediaAsset>();
        var warnings = ExtractWarnings(root);

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var b64 = Str(item, "b64_json");
                var url = Str(item, "url");
                if (b64 is not null)
                    outputs.Add(new MediaAsset(b64, Str(item, "mime") ?? "image/png"));
                else if (url is not null)
                    outputs.Add(await MaterializeAsync(url, "image/png", ct).ConfigureAwait(false));
            }
        }
        return new MediaGenerateResult(outputs, warnings);
    }

    private async Task<MediaGenerateResult> GenerateVideoAsync(MediaGenerateRequest request, CancellationToken ct)
    {
        var doc = new System.Text.Json.Nodes.JsonObject
        {
            ["model"] = request.Model.Id,
            ["prompt"] = request.Prompt,
        };
        if (request.Aspect is not null && request.Aspect != "auto") doc["aspect_ratio"] = request.Aspect;
        if (request.Resolution is not null) doc["resolution"] = request.Resolution;
        if (request.Duration is not null) doc["duration"] = request.Duration.Value;
        if (request.Sound is not null) doc["sound"] = request.Sound.Value;
        if (request.Start is not null) doc["start_image"] = $"data:{request.Start.Mime};base64,{request.Start.DataBase64}";
        if (request.End is not null) doc["end_image"] = $"data:{request.End.Mime};base64,{request.End.DataBase64}";
        if (request.References is { Count: > 0 })
        {
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var asset in request.References)
                arr.Add($"data:{asset.Mime};base64,{asset.DataBase64}");
            doc["references"] = arr;
        }

        using var res = await SendAsync(HttpMethod.Post, $"{_baseUrl}/videos/generations", doc, ct).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = parsed.RootElement;
        var warnings = ExtractWarnings(root);

        // 同步响应：data[].b64_json / url
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            var outputs = new List<MediaAsset>();
            foreach (var item in data.EnumerateArray())
            {
                var b64 = Str(item, "b64_json");
                var url = Str(item, "url");
                if (b64 is not null) outputs.Add(new MediaAsset(b64, Str(item, "mime") ?? "video/mp4"));
                else if (url is not null) outputs.Add(await MaterializeAsync(url, "video/mp4", ct).ConfigureAwait(false));
            }
            if (outputs.Count > 0) return new MediaGenerateResult(outputs, warnings);
        }

        // 异步响应：{ id, status } -> 轮询 /videos/{id}
        var id = Str(root, "id") ?? Str(root, "video_id");
        if (id is not null)
        {
            for (var i = 0; i < _maxPolls; i++)
            {
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                using var poll = await SendAsync(HttpMethod.Get, $"{_baseUrl}/videos/{Uri.EscapeDataString(id)}", null, ct).ConfigureAwait(false);
                using var pdoc = JsonDocument.Parse(await poll.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                var p = pdoc.RootElement;
                var status = Str(p, "status") ?? "";
                if (status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("succeeded", StringComparison.OrdinalIgnoreCase))
                {
                    var outs = new List<MediaAsset>();
                    await CollectVideoAssetsAsync(p, outs, ct).ConfigureAwait(false);
                    if (outs.Count > 0) return new MediaGenerateResult(outs, ExtractWarnings(p));
                }
                if (status.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("cancelled", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Video job {id} {status}: {Str(p, "error") ?? Str(p, "failure") ?? "unknown error"}");
            }
            throw new TimeoutException($"Video job {id} did not complete within {_maxPolls} polls.");
        }
        return new MediaGenerateResult([], warnings);
    }

    private async Task CollectVideoAssetsAsync(JsonElement p, List<MediaAsset> outs, CancellationToken ct)
    {
        if (p.TryGetProperty("videos", out var videos) && videos.ValueKind == JsonValueKind.Array)
            foreach (var v in videos.EnumerateArray()) await AddAssetAsync(v, outs, ct).ConfigureAwait(false);
        if (p.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var v in data.EnumerateArray()) await AddAssetAsync(v, outs, ct).ConfigureAwait(false);
        var url = Str(p, "url") ?? Str(p, "video_url");
        if (url is not null && outs.Count == 0)
            outs.Add(await MaterializeAsync(url, "video/mp4", ct).ConfigureAwait(false));
    }

    private async Task AddAssetAsync(JsonElement item, List<MediaAsset> outs, CancellationToken ct)
    {
        var b64 = Str(item, "b64_json") ?? Str(item, "base64");
        var url = Str(item, "url");
        if (b64 is not null) outs.Add(new MediaAsset(b64, Str(item, "mime") ?? "video/mp4"));
        else if (url is not null) outs.Add(await MaterializeAsync(url, "video/mp4", ct).ConfigureAwait(false));
    }

    private async Task<MediaAsset> MaterializeAsync(string url, string fallbackMime, CancellationToken ct)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma > 0)
            {
                var meta = url[5..comma];
                var dataMime = meta.Split(';')[0];
                var isBase64 = meta.Contains(";base64", StringComparison.OrdinalIgnoreCase);
                var payload = url[(comma + 1)..];
                return isBase64
                    ? new MediaAsset(payload, dataMime)
                    : new MediaAsset(Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)), dataMime);
            }
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req);
        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var mime = res.Content.Headers.ContentType?.MediaType ?? fallbackMime;
        return new MediaAsset(Convert.ToBase64String(bytes), mime);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, System.Text.Json.Nodes.JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        ApplyAuth(req);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Media API {(int)res.StatusCode}: {text[..Math.Min(text.Length, 400)]}");
        }
        return res;
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        if (!string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
    }

    private static IReadOnlyList<string> ExtractWarnings(JsonElement root) =>
        root.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
            ? w.EnumerateArray().Select(x => x.ToString()).ToArray()
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
