using System.Text.Json;
using OpenCodeNet.Core.Infrastructure;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev artifact.ts：把工具产物登记为可追溯工件（存入 BlobStore + 元数据）。</summary>
public sealed class ArtifactTool : IAgentTool
{
    public string Name => "artifact";
    public bool IsReadOnly => false;

    public string Description =>
        "登记一个工件（标题、类型、内容/URI），内容寻址存储到 .opencode-net/blobs，返回工件 ID 便于引用。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "title": { "type": "string", "description": "工件标题" },
        "type": { "type": "string", "description": "MIME 类型或类别，如 text/markdown、application/json" },
        "content": { "type": "string", "description": "工件文本内容" },
        "uri": { "type": "string", "description": "可选：外部资源 URI" }
      },
      "required": ["title"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var title = JsonArgs.RequireString(args, "title");
        var type = JsonArgs.OptionalString(args, "type") ?? "text/plain";
        var content = JsonArgs.OptionalString(args, "content") ?? "";
        var uri = JsonArgs.OptionalString(args, "uri");

        var blobs = new BlobStore(context.WorkspaceRoot);
        var hash = blobs.PutText(content);
        var dir = Path.Combine(context.WorkspaceRoot, ".opencode-net", "artifacts");
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString("N")[..8];
        var meta = new { id, title, type, contentHash = hash, uri, createdAt = DateTimeOffset.UtcNow };
        File.WriteAllText(Path.Combine(dir, id + ".json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        return Task.FromResult(new ToolResult($"Artifact {id}: {title} ({type}, blob={hash[..12]}…)"));
    }
}

/// <summary>对齐 origin/dev automation.ts：通过工具管理自动化任务（增删改查）。</summary>
public sealed class AutomationTool : IAgentTool
{
    public string Name => "automation";
    public bool IsReadOnly => false;

    public string Description =>
        "管理自动化任务：列出、创建（名称/提示词/触发方式 cron|event|manual）、启用/停用、删除。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "action": { "type": "string", "enum": ["list", "add", "remove", "enable", "disable"] },
        "id": { "type": "string" },
        "name": { "type": "string" },
        "prompt": { "type": "string" },
        "trigger": { "type": "string" },
        "schedule": { "type": "string" }
      },
      "required": ["action"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var store = new AutomationStore(context.WorkspaceRoot);
        var action = JsonArgs.RequireString(args, "action").ToLowerInvariant();
        switch (action)
        {
            case "list":
                var all = store.List();
                return Task.FromResult(new ToolResult(all.Count == 0 ? "暂无自动化任务" :
                    string.Join("\n", all.Select(a =>
                    {
                        var flag = a.Enabled ? "on" : "off";
                        return $"- {a.Id}: [{flag}] {a.Name} ({a.Trigger})";
                    }))));
            case "add":
                var name = JsonArgs.RequireString(args, "name");
                var prompt = JsonArgs.RequireString(args, "prompt");
                var trigger = JsonArgs.OptionalString(args, "trigger") ?? "manual";
                var created = store.Add(name, prompt, trigger, JsonArgs.OptionalString(args, "schedule"));
                return Task.FromResult(new ToolResult($"已创建自动化 {created.Id}: {created.Name}"));
            case "remove":
                var rid = JsonArgs.RequireString(args, "id");
                var removed = store.Remove(rid);
                return Task.FromResult(new ToolResult(removed ? $"已删除 {rid}" : $"不存在 {rid}", !removed));
            case "enable":
            case "disable":
                var eid = JsonArgs.RequireString(args, "id");
                var ok = store.SetEnabled(eid, action == "enable");
                return Task.FromResult(new ToolResult(ok ? $"已更新 {eid}" : $"不存在 {eid}", !ok));
            default:
                return Task.FromResult(new ToolResult($"未知操作: {action}", true));
        }
    }
}
