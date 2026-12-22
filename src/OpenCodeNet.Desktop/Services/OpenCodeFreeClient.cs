using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenCodeNet.Desktop.Services;

public sealed record DeviceCodeResult(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int Interval,
    int ExpiresIn);

public sealed record OpenCodeModelInfo(string Id, string Name, bool Free, string? ContextLength);

/// <summary>
/// OpenCode 账号体系与免费模型服务（对齐 OpenCode Console 设备码 OAuth + Zen 公开模型目录）。
/// - 设备码登录：POST {console}/auth/device/code → 轮询 /auth/device/token → GET /api/user, /api/orgs
/// - 公开模型目录：GET https://opencode.ai/zen/v1/models（带本地缓存 + 离线回退）
/// - 未登录时以 Bearer "public" 启用零成本模型（对齐 OpenCode 免费模式）。
/// </summary>
public sealed class OpenCodeFreeClient
{
    public const string ConsoleServer = "https://opencode.ai/console";
    public const string ModelsUrl = "https://opencode.ai/zen/v1/models";
    public const string InferenceBaseUrl = "https://opencode.ai/inference/openai/v1";
    public const string ClientId = "opencode-cli";
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly string _cachePath;

    public OpenCodeFreeClient(HttpClient? http = null, string? cachePath = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _cachePath = cachePath ?? "";
    }

    /// <summary>申请设备码登录。</summary>
    public async Task<DeviceCodeResult> StartDeviceLoginAsync(CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new { client_id = ClientId, supports_org_scope = true });
        using var req = new HttpRequestMessage(HttpMethod.Post, ConsoleServer + "/auth/device/code")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var res = await _http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        return new DeviceCodeResult(
            Str(root, "device_code") ?? "",
            Str(root, "user_code") ?? "",
            Str(root, "verification_uri_complete") ?? Str(root, "verification_uri") ?? ConsoleServer,
            root.TryGetProperty("interval", out var i) ? i.GetInt32() : 5,
            root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 600);
    }

    /// <summary>
    /// 轮询设备码令牌。返回 null 表示用户尚未确认（authorization_pending / slow_down）。
    /// </summary>
    public async Task<OpenCodeAccount?> PollDeviceTokenAsync(
        DeviceCodeResult device,
        CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            grant_type = DeviceGrant,
            device_code = device.DeviceCode,
            client_id = ClientId,
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, ConsoleServer + "/auth/device/token")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var res = await _http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            if (text.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("slow_down", StringComparison.OrdinalIgnoreCase))
                return null;
            return null;
        }

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var access = Str(root, "access_token") ?? "";
        var refresh = Str(root, "refresh_token");
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

        var account = new OpenCodeAccount
        {
            Kind = "oauth",
            AccessToken = access,
            RefreshToken = refresh,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn),
        };

        // 并行读取账号信息（失败不影响登录成功）
        await TryFillProfileAsync(account, access, ct);
        return account;
    }

    /// <summary>用 API Key（服务账号）连接。</summary>
    public async Task<OpenCodeAccount> ConnectWithKeyAsync(string apiKey, CancellationToken ct = default)
    {
        var account = new OpenCodeAccount { Kind = "key", ApiKey = apiKey.Trim() };
        await TryFillProfileAsync(account, account.ApiKey, ct);
        return account;
    }

    /// <summary>撤销 OAuth 令牌。</summary>
    public async Task RevokeAsync(OpenCodeAccount account, CancellationToken ct = default)
    {
        if (account.Kind != "oauth" || string.IsNullOrEmpty(account.RefreshToken)) return;
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                token = account.RefreshToken,
                token_type_hint = "refresh_token",
                client_id = ClientId,
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, ConsoleServer + "/auth/oauth/revoke")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await _http.SendAsync(req, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            // 撤销失败不影响本地登出
        }
    }

    /// <summary>拉取公开模型目录（带缓存与离线回退）。</summary>
    public async Task<IReadOnlyList<OpenCodeModelInfo>> FetchModelsAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.GetAsync(ModelsUrl, ct);
            res.EnsureSuccessStatusCode();
            var json = await res.Content.ReadAsStringAsync(ct);
            var models = ParseModels(json);
            if (models.Count > 0)
            {
                SaveCache(json);
                return models;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            // 网络不可用时使用缓存/离线目录
        }
        var cached = LoadCache();
        return cached.Count > 0 ? cached : ProviderCatalog.FreeModels();
    }

    public static IReadOnlyList<OpenCodeModelInfo> ParseModels(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<OpenCodeModelInfo>();
        JsonElement items;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            items = doc.RootElement;
        else if (doc.RootElement.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array)
            items = m;
        else
            return list;

        foreach (var el in items.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = Str(el, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var name = Str(el, "name") ?? id;
            var free = !el.TryGetProperty("cost", out var cost) || IsFreeCost(cost);
            var ctx = el.TryGetProperty("context_length", out var cEl) ? cEl.ToString() : null;
            list.Add(new OpenCodeModelInfo(id!, name ?? id!, free, ctx));
        }
        return list;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool IsFreeCost(JsonElement cost)
    {
        if (cost.ValueKind != JsonValueKind.Object) return true;
        foreach (var prop in cost.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var v) && v > 0)
                return false;
        }
        return true;
    }

    private void SaveCache(string json)
    {
        if (string.IsNullOrEmpty(_cachePath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            File.WriteAllText(_cachePath, json);
        }
        catch (IOException) { }
    }

    private IReadOnlyList<OpenCodeModelInfo> LoadCache()
    {
        if (string.IsNullOrEmpty(_cachePath) || !File.Exists(_cachePath)) return [];
        try { return ParseModels(File.ReadAllText(_cachePath)); }
        catch (Exception ex) when (ex is JsonException or IOException) { return []; }
    }

    private async Task TryFillProfileAsync(OpenCodeAccount account, string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ConsoleServer + "/api/user");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await _http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                account.Email = Str(doc.RootElement, "email");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            // 账号信息读取失败不影响连接
        }
    }
}
