using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Identity;

public sealed class IdentitySignInRequiredException(string identityId, string name)
    : Exception($"sign in to {name} in /connect (identity: {identityId})")
{
    public string IdentityId { get; } = identityId;
    public string Name { get; } = name;
}

/// <summary>
/// 企业身份联合管理器（对齐 specs/v2/identities.md）：
/// - oidc：discovery + 授权码 + PKCE + loopback callback + refresh + 凭证绑定 issuer/client_id；
/// - command：执行程序获取 token，默认缓存 5 分钟；
/// - 凭证统一存放在全局 identity:&lt;id&gt;，供 provider 与 MCP 每次请求解析 Bearer token 或 {identity:&lt;id&gt;}。
/// </summary>
public sealed class IdentityManager
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
    private const long RefreshMarginMs = 30_000;
    private const long OpaqueRefreshMs = 3_600_000;
    private const long CommandCacheMs = 300_000;

    private readonly string _credentialsPath;
    private readonly HttpClient _http;
    private readonly Func<IdentityConfig, Uri, CancellationToken, Task<string>> _codeReceiver;
    private readonly Func<IdentityConfig, CancellationToken, Task<string>> _commandRunner;
    private readonly object _gate = new();
    private readonly Dictionary<string, IdentityCredential> _credentials;
    private readonly Dictionary<string, (string Token, long ExpiresAtMs)> _commandCache = new(StringComparer.Ordinal);

    public IdentityManager(
        string workspaceRoot,
        HttpClient? http = null,
        Func<IdentityConfig, Uri, CancellationToken, Task<string>>? codeReceiver = null,
        Func<IdentityConfig, CancellationToken, Task<string>>? commandRunner = null)
    {
        _credentialsPath = Path.Combine(workspaceRoot, ".opencode-net", "credentials.json");
        _http = http ?? new HttpClient();
        _codeReceiver = codeReceiver ?? LoopbackReceiveCodeAsync;
        _commandRunner = commandRunner ?? RunCommandAsync;
        _credentials = LoadCredentials();
    }

    private static string Key(string id) => "identity:" + id;

    public IReadOnlyDictionary<string, IdentityConfig> LoadConfigs()
    {
        var root = Path.GetDirectoryName(_credentialsPath)!;
        var configPath = Path.Combine(Path.GetDirectoryName(root)!, "opencode-net.json");
        return File.Exists(configPath)
            ? IdentityConfig.LoadFromJson(File.ReadAllText(configPath))
            : new Dictionary<string, IdentityConfig>();
    }

    private Dictionary<string, IdentityCredential> LoadCredentials()
    {
        if (!File.Exists(_credentialsPath)) return new Dictionary<string, IdentityCredential>(StringComparer.Ordinal);
        try
        {
            var list = JsonSerializer.Deserialize<List<IdentityCredential>>(File.ReadAllText(_credentialsPath), JsonOpts) ?? [];
            return list.ToDictionary(c => c.Key, StringComparer.Ordinal);
        }
        catch (JsonException) { return new Dictionary<string, IdentityCredential>(StringComparer.Ordinal); }
    }

    private void SaveCredentials()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_credentialsPath)!);
        var tmp = _credentialsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_credentials.Values.ToList(), JsonOpts));
        File.Move(tmp, _credentialsPath, overwrite: true);
    }

    private void Store(IdentityCredential cred)
    {
        lock (_gate)
        {
            _credentials[cred.Key] = cred;
            SaveCredentials();
        }
    }

    public IdentityCredential? GetCredential(string id, IdentityConfig? config = null)
    {
        lock (_gate)
        {
            if (!_credentials.TryGetValue(Key(id), out var cred)) return null;
            if (config is not null && !IsBound(cred, config)) return null;
            return cred;
        }
    }

    private static bool IsBound(IdentityCredential cred, IdentityConfig config)
    {
        if (!string.IsNullOrEmpty(config.Issuer) && !string.Equals(cred.Issuer, config.Issuer, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(config.ClientId) && !string.Equals(cred.ClientId, config.ClientId, StringComparison.Ordinal))
            return false;
        return true;
    }

    public bool SignOut(string id)
    {
        lock (_gate)
        {
            var removed = _credentials.Remove(Key(id));
            var hadCache = _commandCache.Remove(id);
            if (removed) SaveCredentials();
            return removed || hadCache;
        }
    }

    // ---------- OIDC discovery + PKCE ----------
    public async Task<OidcDiscoveryDocument> DiscoverAsync(IdentityConfig config, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.Issuer))
            throw new InvalidOperationException($"identity '{config.Id}' 缺少 issuer");
        var url = config.Issuer!.TrimEnd('/') + "/.well-known/openid-configuration";
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        return new OidcDiscoveryDocument(
            Get(root, "authorization_endpoint") ?? throw new InvalidOperationException("discovery 缺少 authorization_endpoint"),
            Get(root, "token_endpoint") ?? throw new InvalidOperationException("discovery 缺少 token_endpoint"),
            Get(root, "jwks_uri"),
            Get(root, "issuer"));
    }

    public string RedirectUri(IdentityConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.RedirectUri)) return config.RedirectUri!;
        var port = config.CallbackPort ?? FindFreePort();
        return $"http://127.0.0.1:{port}/callback";
    }

    public async Task<string> BuildAuthorizationUrlAsync(
        IdentityConfig config, string redirectUri, string state, string codeChallenge, CancellationToken ct = default)
    {
        var disc = await DiscoverAsync(config, ct);
        var scope = string.IsNullOrWhiteSpace(config.Scope) ? "openid" : config.Scope!;
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = config.ClientId ?? throw new InvalidOperationException($"identity '{config.Id}' 缺少 client_id"),
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
        };
        return disc.AuthorizationEndpoint + (disc.AuthorizationEndpoint.Contains('?') ? "&" : "?") +
               string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>执行完整 OIDC 登录：discovery → PKCE → loopback 收码 → 换取 token → 存储凭证。</summary>
    public async Task<IdentityCredential> SignInOidcAsync(string id, CancellationToken ct = default)
    {
        var config = FindConfig(id);
        var redirect = RedirectUri(config);
        var pkce = IdentityCrypto.CreatePkce();
        var state = IdentityCrypto.RandomState();
        var authUrl = await BuildAuthorizationUrlAsync(config, redirect, state, pkce.Challenge, ct);

        // codeReceiver 负责触发浏览器（或远程设备流）并返回回调的 authorization code
        var code = await _codeReceiver(config, new Uri(authUrl, UriKind.Absolute), ct);
        return await ExchangeCodeAsync(config, code, redirect, pkce.Verifier, ct);
    }

    public async Task<IdentityCredential> ExchangeCodeAsync(
        IdentityConfig config, string code, string redirectUri, string codeVerifier, CancellationToken ct = default)
    {
        var disc = await DiscoverAsync(config, ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = config.ClientId ?? "",
            ["code_verifier"] = codeVerifier,
        };
        if (!string.IsNullOrEmpty(config.ClientSecret)) form["client_secret"] = config.ClientSecret!;
        var token = await RequestTokenAsync(disc.TokenEndpoint, form, ct);
        var cred = BuildCredential(config, token);
        Store(cred);
        return cred;
    }

    public async Task<IdentityCredential> RefreshAsync(string id, CancellationToken ct = default)
    {
        var config = FindConfig(id);
        var cred = GetCredential(id, config) ?? throw new IdentitySignInRequiredException(id, config.Name ?? id);
        if (string.IsNullOrEmpty(cred.RefreshToken))
            throw new IdentitySignInRequiredException(id, config.Name ?? id);
        var disc = await DiscoverAsync(config, ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = cred.RefreshToken!,
            ["client_id"] = config.ClientId ?? "",
        };
        if (!string.IsNullOrEmpty(config.ClientSecret)) form["client_secret"] = config.ClientSecret!;
        var token = await RequestTokenAsync(disc.TokenEndpoint, form, ct);
        var refreshed = BuildCredential(config, token, previous: cred);
        Store(refreshed);
        return refreshed;
    }

    private async Task<IdentityToken> RequestTokenAsync(
        string endpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var resp = await _http.PostAsync(endpoint, content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"token endpoint 返回 {(int)resp.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var access = Get(root, "access_token") ?? throw new InvalidOperationException("token 响应缺少 access_token");
        var idToken = Get(root, "id_token");
        var refresh = Get(root, "refresh_token");
        long? expires = null;
        if (root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt64(out var sec))
            expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + sec * 1000;
        return new IdentityToken(access, idToken, refresh, expires);
    }

    private static IdentityCredential BuildCredential(IdentityConfig config, IdentityToken token, IdentityCredential? previous = null)
    {
        var exp = token.ExpiresAtMs ?? IdentityCrypto.JwtExpiryMs(token.AccessToken);
        // refresh 未返回 ID token 时，未过期则复用旧的（对齐 identities.md）
        var idToken = token.IdToken ?? (previous is not null && NextExpiry(previous) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            ? previous.IdToken : null);
        var refresh = token.RefreshToken ?? previous?.RefreshToken;
        return new IdentityCredential(
            Key(config.Id), config.Id, config.Issuer, config.ClientId,
            token.AccessToken, idToken, refresh, exp, IdentityCrypto.JwtSubject(token.AccessToken) ?? previous?.Subject);
    }

    // ---------- Command 身份 ----------
    public async Task<IdentityCredential> SignInCommandAsync(string id, CancellationToken ct = default)
    {
        var config = FindConfig(id);
        var token = await RunCommandAsync(config, ct);
        var cred = new IdentityCredential(Key(id), id, null, null, token, null, null,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + CommandCacheMs);
        Store(cred);
        return cred;
    }

    private static async Task<string> RunCommandAsync(IdentityConfig config, CancellationToken ct)
    {
        if (config.Command is null || config.Command.Count == 0)
            throw new InvalidOperationException($"command identity '{config.Id}' 缺少 command");
        var psi = new ProcessStartInfo(config.Command[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in config.Command.Skip(1)) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动命令 {config.Command[0]}");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"命令失败 ({proc.ExitCode}): {await proc.StandardError.ReadToEndAsync(ct)}");
        var text = stdout.Trim();
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString()!;
        }
        catch (JsonException) { /* 裸 token */ }
        return text;
    }

    // ---------- Token resolution ----------
    public IdentityConfig FindConfig(string id)
    {
        var configs = LoadConfigs();
        if (!configs.TryGetValue(id, out var cfg))
            throw new InvalidOperationException($"identity '{id}' isn't defined");
        return cfg;
    }

    public async Task<string> GetTokenAsync(string id, CancellationToken ct = default)
    {
        var config = FindConfig(id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (config.Type == IdentityKind.Command)
        {
            lock (_gate)
                if (_commandCache.TryGetValue(id, out var cached) && cached.ExpiresAtMs > now)
                    return cached.Token;
            var token = await _commandRunner(config, ct);
            lock (_gate)
                _commandCache[id] = (token, now + CommandCacheMs);
            return token;
        }

        var cred = GetCredential(id, config);
        if (cred is null) throw new IdentitySignInRequiredException(id, config.Name ?? id);
        var expiry = NextExpiry(cred);
        if (expiry.HasValue && expiry.Value - RefreshMarginMs <= now)
        {
            if (!string.IsNullOrEmpty(cred.RefreshToken))
                return (await RefreshAsync(id, ct)).ToToken().Bearer(config.Token);
            throw new IdentitySignInRequiredException(id, config.Name ?? id);
        }
        if (!expiry.HasValue && cred.RefreshToken is not null && now - (cred.ExpiresAtMs ?? now) > OpaqueRefreshMs)
        {
            try { return (await RefreshAsync(id, ct)).ToToken().Bearer(config.Token); }
            catch (IdentitySignInRequiredException) { throw; }
            catch (Exception) { /* 刷新失败则继续用当前 token */ }
        }
        return cred.ToToken().Bearer(config.Token);
    }

    private static long? NextExpiry(IdentityCredential cred)
    {
        if (cred.ExpiresAtMs.HasValue) return cred.ExpiresAtMs.Value;
        return IdentityCrypto.JwtExpiryMs(cred.AccessToken);
    }

    /// <summary>解析 `{identity:&lt;id&gt;}` 占位符；其它值原样返回。每次请求调用以使用最新 token。</summary>
    public async Task<string> ResolveHeaderValueAsync(string value, CancellationToken ct = default)
    {
        var m = Regex.Match(value, @"^\{identity:([^}]+)\}$");
        return m.Success ? await GetTokenAsync(m.Groups[1].Value, ct) : value;
    }

    // ---------- Loopback receiver ----------
    private static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<string> LoopbackReceiveCodeAsync(
        IdentityConfig config, Uri authUrl, CancellationToken ct)
    {
        var redirect = new Uri(config.RedirectUri ??
            $"http://127.0.0.1:{config.CallbackPort ?? FindFreePort()}/callback");
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://{redirect.Host}:{redirect.Port}/");
        listener.Start();
        try
        {
            // 尽量打开系统浏览器（失败不影响手动打开 authUrl）
            TryOpenBrowser(authUrl.AbsoluteUri);
            var ctx = await listener.GetContextAsync().WaitAsync(ct);
            var code = ctx.Request.QueryString["code"];
            var resp = ctx.Response;
            var html = Encoding.UTF8.GetBytes(code is null
                ? "<html><body>登录失败：未收到授权码，请关闭此页面。</body></html>"
                : "<html><body>登录成功，可以关闭此页面。</body></html>");
            resp.ContentType = "text/html; charset=utf-8";
            resp.ContentLength64 = html.Length;
            await resp.OutputStream.WriteAsync(html, ct);
            resp.Close();
            return code ?? throw new InvalidOperationException("loopback 回调缺少 code");
        }
        finally { listener.Stop(); }
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd" : (OperatingSystem.IsMacOS() ? "open" : "xdg-open"),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (OperatingSystem.IsWindows()) psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(OperatingSystem.IsWindows() ? $"start \"\" \"{url}\"" : url);
            Process.Start(psi);
        }
        catch (Exception) { /* 浏览器不可用，用户可手动打开 */ }
    }

    private static string? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
