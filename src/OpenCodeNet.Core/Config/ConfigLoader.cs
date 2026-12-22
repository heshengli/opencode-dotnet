using System.Text.Json;
using OpenCodeNet.Core.Agents;

namespace OpenCodeNet.Core.Config;

public sealed class OpenCodeNetConfig
{
    public string? Model { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKeyEnv { get; set; }
    public int? MaxSteps { get; set; }
    public double? Temperature { get; set; }
    public JsonElement? Permission { get; set; }
}

public static class ConfigLoader
{
    public const string FileName = "opencode-net.json";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static OpenCodeNetConfig Load(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, FileName);
        if (!File.Exists(path)) return new OpenCodeNetConfig();
        try
        {
            return JsonSerializer.Deserialize<OpenCodeNetConfig>(File.ReadAllText(path), JsonOpts) ?? new OpenCodeNetConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"配置文件 {FileName} 解析失败: {ex.Message}", ex);
        }
    }

    /// <summary>原子写回配置，供 Desktop 设置页使用；保留原 Permission 节点。</summary>
    public static void Save(string workspaceRoot, OpenCodeNetConfig config)
    {
        Directory.CreateDirectory(workspaceRoot);
        var path = Path.Combine(workspaceRoot, FileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    public static string? LoadAgentsMd(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, "AGENTS.md");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
