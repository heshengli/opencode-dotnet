using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OpenCodeNet.Desktop.Services;

/// <summary>
/// 各供应商的本地 API 密钥凭据（对齐 OpenCode 的 credential 表，按 provider id 索引）。
/// 独立持久化到 .opencode-net/credentials.json，不写入 opencode-net.json。
/// 解析优先级：环境变量 &gt; 本地凭据 &gt; 供应商内置默认值（如 public / codebuddy）。
/// </summary>
public sealed class ProviderCredentialStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public ProviderCredentialStore(string workspaceRoot)
    {
        DirectoryPath = Path.Combine(workspaceRoot, ".opencode-net");
        FilePath = Path.Combine(DirectoryPath, "credentials.json");
    }

    public string DirectoryPath { get; }
    public string FilePath { get; }

    public Dictionary<string, string> Load()
    {
        if (!File.Exists(FilePath)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath), JsonOpts);
            return data is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Save(string providerId, string apiKey)
    {
        var all = Load();
        all[providerId] = apiKey;
        Write(all);
    }

    public void Remove(string providerId)
    {
        var all = Load();
        all.Remove(providerId);
        Write(all);
    }

    public string? Get(string providerId) =>
        Load().TryGetValue(providerId, out var key) ? key : null;

    private void Write(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(DirectoryPath);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOpts));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
