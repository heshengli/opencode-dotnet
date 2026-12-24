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
    /// <summary>MCP 服务器配置（对齐 origin/dev mcp）。</summary>
    public JsonElement? Mcp { get; set; }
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

    /// <summary>解析配置中的 mcp 节点（对齐 origin/dev：{"mcp":{"name":{...}}}）。</summary>
    public static IReadOnlyList<Mcp.McpServerConfig> LoadMcpServers(string workspaceRoot)
    {
        var cfg = Load(workspaceRoot);
        if (cfg.Mcp is null || cfg.Mcp.Value.ValueKind != JsonValueKind.Object) return [];
        var list = new List<Mcp.McpServerConfig>();
        foreach (var p in cfg.Mcp.Value.EnumerateObject())
        {
            var v = p.Value;
            if (v.ValueKind != JsonValueKind.Object) continue;
            string? Str(string n) => v.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            var type = Str("type") ?? (Str("command") is not null ? "stdio" : "http");
            var args = v.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.ToString()).ToList() : null;
            var env = v.TryGetProperty("environment", out var e) && e.ValueKind == JsonValueKind.Object
                ? e.EnumerateObject().ToDictionary(k => k.Name, k => k.Value.ToString()) : null;
            list.Add(new Mcp.McpServerConfig(p.Name, type, Str("command"), args, Str("url"), Str("cwd") ?? Str("workingDirectory"), env));
        }
        return list;
    }

    /// <summary>加载所有指令文件（对齐 origin/dev instructions/builtins.ts：AGENTS.md + .opencode/instructions/*.md）。</summary>
    public static IReadOnlyList<string> LoadInstructions(string workspaceRoot)
    {
        var list = new List<string>();
        var agents = LoadAgentsMd(workspaceRoot);
        if (!string.IsNullOrWhiteSpace(agents)) list.Add(agents);
        foreach (var dir in new[] {
            Path.Combine(workspaceRoot, ".opencode", "instructions"),
            Path.Combine(workspaceRoot, ".opencode-net", "instructions") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.md").OrderBy(x => x))
                list.Add(File.ReadAllText(f));
        }
        return list;
    }
}
