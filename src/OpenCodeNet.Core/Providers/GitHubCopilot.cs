using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Services;

namespace OpenCodeNet.Core.Providers;

public sealed record CopilotDeviceCode(
    string VerificationUri,
    string UserCode,
    string DeviceCode,
    int Interval,
    int ExpiresIn);

public sealed record CopilotToken(string AccessToken, string? ApiBaseUrl = null, bool ChatEnabled = true);

public sealed record CopilotModelVariant(
    string Id,
    IReadOnlyDictionary<string, object?>? Settings = null,
    IReadOnlyDictionary<string, object?>? Body = null);

public sealed record CopilotAutoRoute(string SessionToken, long ExpiresAtMs, string SelectedModelId);

public sealed record CopilotModelInfo(
    string Id, string Name, string Version, string Family,
    int? ContextWindow, int? MaxPromptTokens, int? MaxOutputTokens,
    bool SupportsStreaming, bool SupportsToolCalls, IReadOnlyList<string> SupportedEndpoints,
    double? InputPrice, double? OutputPrice,
    bool Enabled = true,
    bool Auto = false,
    bool IsChatFallback = false,
    double? AutoDiscount = null,
    double? CacheReadPrice = null,
    bool IsImage = false,
    string Endpoint = "chat",
    string? Package = null,
    string? BaseUrl = null,
    bool SupportsVision = false,
    bool SupportsStructuredOutputs = false,
    bool SupportsAdaptiveThinking = false,
    bool MaxThinkingBudgetSet = false,
    int? MaxThinkingBudget = null,
    int? MinThinkingBudget = null,
    IReadOnlyList<string>? ReasoningEfforts = null,
    IReadOnlyList<string>? VisionMediaTypes = null,
    IReadOnlyList<CopilotModelVariant>? Variants = null);

/// <summary>
/// GitHub Copilot 提供器（对齐 packages/core/src/github-copilot/models.ts 与 plugin/provider/github-copilot.ts）：
/// 设备码登录、用户 chat_enabled 检查、{baseURL}/models 模型发现与 /chat/completions 适配。
/// </summary>
public sealed class GitHubCopilotProvider
{
    public const string ClientId = "Ov23li8tweQw6odWQebz";
    public const string ApiVersion = "2026-08-01";
    public const string UserApiVersion = "2025-04-01";
    public const string DefaultApiBaseUrl = "https://api.githubcopilot.com";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly string _apiBaseUrl;

    public GitHubCopilotProvider(HttpClient? http = null, string apiBaseUrl = DefaultApiBaseUrl)
    {
        _http = http ?? new HttpClient();
        _apiBaseUrl = apiBaseUrl.TrimEnd('/');
    }

    public static IReadOnlyDictionary<string, string> RequestHeaders(string? token = null)
    {
        var headers = new Dictionary<string, string>
        {
            ["X-GitHub-Api-Version"] = ApiVersion,
            ["Copilot-Integration-Id"] = "vscode-chat",
            ["Editor-Version"] = "vscode/1.99.0",
            ["Editor-Plugin-Version"] = "copilot-chat/0.30.0",
        };
        if (!string.IsNullOrEmpty(token)) headers["Authorization"] = "Bearer " + token;
        return headers;
    }

    // ---------- Device code sign-in ----------
    public async Task<CopilotDeviceCode> StartDeviceLoginAsync(CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = "read:user",
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code") { Content = content };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        return new CopilotDeviceCode(
            S(r, "verification_uri") ?? throw new InvalidOperationException("缺少 verification_uri"),
            S(r, "user_code") ?? throw new InvalidOperationException("缺少 user_code"),
            S(r, "device_code") ?? throw new InvalidOperationException("缺少 device_code"),
            r.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var i) ? i : 5,
            r.TryGetProperty("expires_in", out var ex) && ex.TryGetInt32(out var e) ? e : 900);
    }

    public async Task<CopilotToken> PollDeviceTokenAsync(
        string deviceCode, int intervalSeconds = 5, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(15);
        var interval = Math.Max(1, intervalSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token") { Content = content };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var error = S(r, "error");
            if (error == "authorization_pending") continue;
            if (error == "slow_down") { interval += 5; continue; }
            if (error is not null) throw new InvalidOperationException($"Copilot 设备登录失败: {error}");
            var token = S(r, "access_token") ?? throw new InvalidOperationException("Copilot token 响应缺少 access_token");
            var user = await CheckUserAsync(token, ct);
            return new CopilotToken(token, user.ApiBaseUrl, user.ChatEnabled);
        }
        throw new TimeoutException("Copilot 设备登录超时");
    }

    public async Task<(bool ChatEnabled, string? ApiBaseUrl)> CheckUserAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", UserApiVersion);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        var chat = !r.TryGetProperty("chat_enabled", out var ce) || ce.ValueKind != JsonValueKind.False;
        string? api = null;
        if (r.TryGetProperty("endpoints", out var ep) && ep.TryGetProperty("api", out var a) && a.ValueKind == JsonValueKind.String)
            api = a.GetString();
        return (chat, api);
    }

    // ---------- Model discovery ----------
    /// <summary>GET {baseURL}/models 的原始可用快照（已过滤 policy=disabled 与不可用条目）。</summary>
    public async Task<IReadOnlyDictionary<string, CopilotRemoteModel>> DiscoverSnapshotAsync(
        string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBaseUrl + "/models");
        foreach (var (k, v) in RequestHeaders(token)) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return CopilotModelCatalog.Parse(doc.RootElement);
    }

    public async Task<IReadOnlyList<CopilotModelInfo>> DiscoverModelsAsync(string token, CancellationToken ct = default)
    {
        var snapshot = await DiscoverSnapshotAsync(token, ct);
        // 跳过模型选择器不可见的聊天条目（对齐 models.ts / Model.Service 的 enabled 过滤）
        return snapshot.Values
            .Where(m => m.ModelPickerEnabled && CopilotModelCatalog.IsChat(m))
            .Select(m => CopilotModelCatalog.Build(m.Id, m, _apiBaseUrl))
            .ToArray();
    }

    /// <summary>GET {baseURL}/meta 解析账户启用的 Auto tiers；旧部署返回 404/405 时回退标准 tiers。</summary>
    public async Task<IReadOnlyList<string>> LoadTiersAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBaseUrl + "/meta");
        foreach (var (k, v) in RequestHeaders(token)) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound ||
            resp.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed)
            return CopilotModelCatalog.StandardTiers;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return CopilotModelCatalog.ParseTiers(doc.RootElement);
    }

    /// <summary>POST {baseURL}/auto 按当前提示与 tier 选择模型并下发会话 token。</summary>
    public async Task<CopilotAutoRoute?> AutoRouteAsync(
        string token, string prompt, bool hasImage = false, string? tier = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?> { ["prompt"] = prompt };
        if (hasImage) body["has_image"] = true;
        if (!string.IsNullOrEmpty(tier)) body["tier"] = tier;
        using var req = new HttpRequestMessage(HttpMethod.Post, _apiBaseUrl + "/auto")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        foreach (var (k, v) in RequestHeaders(token)) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return CopilotModelCatalog.ParseAutoRoute(doc.RootElement);
    }

    /// <summary>完整模型目录：派生聊天/图像模型、变体与 Auto 虚拟模型。</summary>
    public async Task<IReadOnlyList<CopilotModelInfo>> DiscoverFullCatalogAsync(
        string token, IEnumerable<CopilotModelInfo>? existing = null, CancellationToken ct = default)
    {
        var snapshot = await DiscoverSnapshotAsync(token, ct);
        var tiers = await LoadTiersAsync(token, ct);
        var derived = CopilotModelCatalog.Derive(_apiBaseUrl, snapshot, existing ?? []).ToList();
        if (CopilotModelCatalog.AutoModel(_apiBaseUrl, snapshot, tiers) is { } auto)
            derived.Add(auto);
        return derived;
    }

    public async Task<IReadOnlyList<ModelInfo>> DiscoverModelCatalogAsync(string token, CancellationToken ct = default) =>
        (await DiscoverModelsAsync(token, ct)).Select(m => new ModelInfo(m.Id, "github-copilot", m.Name, m.ContextWindow)).ToList();

    /// <summary>构造带 Copilot 请求头与身份 token 的 OpenAI 兼容聊天模型。</summary>
    public OpenAiCompatibleModel CreateChatModel(string token, string model, string? baseUrl = null) =>
        new(_http, new OpenAiModelOptions
        {
            BaseUrl = baseUrl ?? _apiBaseUrl,
            Model = model,
            DynamicHeaders = RequestHeaders(token)
                .ToDictionary(kv => kv.Key, kv => (Func<CancellationToken, Task<string>>)(_ => Task.FromResult(kv.Value))),
        });

    private static string? S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
