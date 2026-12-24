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

public sealed record CopilotModelInfo(
    string Id, string Name, string Version, string Family,
    int? ContextWindow, int? MaxPromptTokens, int? MaxOutputTokens,
    bool SupportsStreaming, bool SupportsToolCalls, IReadOnlyList<string> SupportedEndpoints,
    double? InputPrice, double? OutputPrice);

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
    public async Task<IReadOnlyList<CopilotModelInfo>> DiscoverModelsAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBaseUrl + "/models");
        foreach (var (k, v) in RequestHeaders(token)) req.Headers.TryAddWithoutValidation(k, v);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var result = new List<CopilotModelInfo>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in data.EnumerateArray())
        {
            // 跳过模型选择器不可见的条目（对齐 models.ts）
            if (item.TryGetProperty("model_picker_enabled", out var picker) && picker.ValueKind == JsonValueKind.False)
                continue;
            var id = S(item, "id");
            if (string.IsNullOrEmpty(id)) continue;
            var caps = item.TryGetProperty("capabilities", out var c) ? c : default;
            var limits = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("limits", out var l) ? l : default;
            var supports = caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("supports", out var s) ? s : default;
            var endpoints = item.TryGetProperty("supported_endpoints", out var se) && se.ValueKind == JsonValueKind.Array
                ? se.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                : ["/chat/completions"];

            double? inputPrice = null, outputPrice = null;
            if (item.TryGetProperty("billing", out var billing) && billing.TryGetProperty("token_prices", out var tp) &&
                tp.TryGetProperty("default", out var def))
            {
                if (def.TryGetProperty("input_price", out var ip) && ip.TryGetDouble(out var ipd)) inputPrice = ipd;
                if (def.TryGetProperty("output_price", out var op) && op.TryGetDouble(out var opd)) outputPrice = opd;
            }
            result.Add(new CopilotModelInfo(
                id!, S(item, "name") ?? id!, S(item, "version") ?? "",
                S(caps, "family") ?? "unknown",
                I(limits, "max_context_window_tokens") ?? I(limits, "max_prompt_tokens"),
                I(limits, "max_prompt_tokens"), I(limits, "max_output_tokens"),
                B(supports, "streaming", true), B(supports, "tool_calls", true), endpoints,
                inputPrice, outputPrice));
        }
        return result;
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
    private static int? I(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : null;
    private static bool B(JsonElement e, string name, bool fallback) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : fallback;
}
