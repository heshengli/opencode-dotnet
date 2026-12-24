using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeNet.Desktop.Services;

/// <summary>
/// OpenCode 账号凭据（对齐 OpenCode 的 Credential.OAuth / Credential.Key）。
/// 凭据仅持久化到 workspace/.opencode-net/account.json，不写入 opencode-net.json。
/// </summary>
public sealed record OpenCodeAccount
{
    public string Kind { get; set; } = "anonymous"; // anonymous | oauth | key
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? ApiKey { get; set; }
    public string? Email { get; set; }
    public string? OrgId { get; set; }
    public string? OrgName { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset ConnectedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool IsConnected => Kind is "oauth" or "key";

    /// <summary>OAuth 令牌是否临近过期，需自动刷新（提前 5 分钟）。</summary>
    [JsonIgnore]
    public bool NeedsRefresh => Kind == "oauth" && !string.IsNullOrEmpty(RefreshToken)
        && ExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow.AddMinutes(5);

    /// <summary>用于推理请求的 Bearer token；未登录时返回 OpenCode 免费模式的匿名 "public"。</summary>
    [JsonIgnore]
    public string EffectiveToken => Kind switch
    {
        "oauth" => AccessToken ?? "public",
        "key" => ApiKey ?? "public",
        _ => "public",
    };

    [JsonIgnore]
    public string DisplayName => Kind switch
    {
        "oauth" => string.IsNullOrEmpty(Email) ? "OpenCode Account" : Email,
        "key" => "OpenCode API Key",
        _ => "OpenCode Free (匿名)",
    };
}

/// <summary>
/// 账号凭据持久化：原子写入，损坏时回退到匿名账号。
/// </summary>
public sealed class OpenCodeAccountStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public OpenCodeAccountStore(string workspaceRoot)
    {
        DirectoryPath = Path.Combine(workspaceRoot, ".opencode-net");
        FilePath = Path.Combine(DirectoryPath, "account.json");
    }

    public string DirectoryPath { get; }
    public string FilePath { get; }

    public OpenCodeAccount Load()
    {
        if (!File.Exists(FilePath)) return new OpenCodeAccount();
        try
        {
            return JsonSerializer.Deserialize<OpenCodeAccount>(File.ReadAllText(FilePath), JsonOpts)
                ?? new OpenCodeAccount();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new OpenCodeAccount();
        }
    }

    public void Save(OpenCodeAccount account)
    {
        Directory.CreateDirectory(DirectoryPath);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(account, JsonOpts));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}
