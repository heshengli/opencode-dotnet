using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Identity;

/// <summary>OIDC 授权码 + PKCE 与 JWT 过期时间解析工具。</summary>
public static class IdentityCrypto
{
    public sealed record PkcePair(string Verifier, string Challenge);

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string RandomState(int bytes = 24) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static PkcePair CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32)); // 43 chars
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return new PkcePair(verifier, challenge);
    }

    /// <summary>读取 JWT payload 的 exp（Unix 秒 → 毫秒）；不验签，仅用于缓存/刷新决策。</summary>
    public static long? JwtExpiryMs(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var sec))
                return sec * 1000;
        }
        catch (Exception) { /* 非标准 JWT 或 opaque token */ }
        return null;
    }

    public static string? JwtSubject(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = Encoding.UTF8.GetString(FromBase64Url(parts[1]));
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("sub", out var sub) && sub.ValueKind == JsonValueKind.String
                ? sub.GetString() : null;
        }
        catch (Exception) { return null; }
    }

    private static byte[] FromBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
