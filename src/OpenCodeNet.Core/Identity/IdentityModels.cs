using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeNet.Core.Identity;

/// <summary>企业身份类型（对齐 specs/v2/identities.md）。</summary>
public enum IdentityKind { Oidc, Command }

public sealed class IdentityConfig
{
    public string Id { get; init; } = "";
    public IdentityKind Type { get; init; } = IdentityKind.Oidc;
    public string? Name { get; init; }

    // OIDC
    public string? Issuer { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? Scope { get; init; }
    /// <summary>"access"（默认）或 "id"。</summary>
    public string? Token { get; init; }
    public int? CallbackPort { get; init; }
    public string? RedirectUri { get; init; }

    // Command
    public IReadOnlyList<string>? Command { get; init; }

    public static IReadOnlyDictionary<string, IdentityConfig> LoadFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, IdentityConfig>(StringComparer.Ordinal);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("identities", out var identities) ||
            identities.ValueKind != JsonValueKind.Object) return result;
        foreach (var p in identities.EnumerateObject())
        {
            var e = p.Value;
            var type = e.TryGetProperty("type", out var t) && t.GetString() == "command"
                ? IdentityKind.Command : IdentityKind.Oidc;
            result[p.Name] = new IdentityConfig
            {
                Id = p.Name,
                Type = type,
                Name = Str(e, "name") ?? p.Name,
                Issuer = Str(e, "issuer"),
                ClientId = Str(e, "client_id"),
                ClientSecret = Str(e, "client_secret"),
                Scope = Str(e, "scope"),
                Token = Str(e, "token"),
                CallbackPort = e.TryGetProperty("callback_port", out var cp) && cp.TryGetInt32(out var cpi) ? cpi : null,
                RedirectUri = Str(e, "redirect_uri"),
                Command = e.TryGetProperty("command", out var cmd) && cmd.ValueKind == JsonValueKind.Array
                    ? cmd.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : null,
            };
        }
        return result;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

public sealed record OidcDiscoveryDocument(
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? JwksUri = null,
    string? Issuer = null);

public sealed record IdentityToken(
    string AccessToken,
    string? IdToken,
    string? RefreshToken,
    long? ExpiresAtMs)
{
    /// <summary>按 token 配置选择要发送的 bearer 值。</summary>
    public string Bearer(string? tokenKind = "access") =>
        string.Equals(tokenKind, "id", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(IdToken)
            ? IdToken! : AccessToken;
}

/// <summary>
/// 身份凭证：全局存储于 identity:&lt;id&gt;，绑定签发时的 issuer 与 client_id，
/// 不匹配时永不发送（对齐 specs/v2/identities.md）。
/// </summary>
public sealed record IdentityCredential(
    string Key,
    string IdentityId,
    string? Issuer,
    string? ClientId,
    string AccessToken,
    string? IdToken,
    string? RefreshToken,
    long? ExpiresAtMs,
    string? Subject = null)
{
    public IdentityToken ToToken() => new(AccessToken, IdToken, RefreshToken, ExpiresAtMs);
}
