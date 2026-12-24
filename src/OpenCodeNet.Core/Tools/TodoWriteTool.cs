using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev packages/core/src/tool/plugin/todo.ts（todowrite）。</summary>
public sealed class TodoWriteTool : IAgentTool
{
    public string Name => "todowrite";
    public bool IsReadOnly => false;

    public string Description =>
        "维护任务清单。用于跟踪多步骤工作的进度：pending（待办）、in_progress（进行中）、completed（已完成）、cancelled（已取消）。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "todos": {
          "type": "array",
          "description": "更新后的完整任务清单",
          "items": {
            "type": "object",
            "properties": {
              "content": { "type": "string", "description": "任务简述" },
              "status": { "type": "string", "enum": ["pending", "in_progress", "completed", "cancelled"] }
            },
            "required": ["content", "status"],
            "additionalProperties": false
          }
        }
      },
      "required": ["todos"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        if (!args.TryGetProperty("todos", out var todos) || todos.ValueKind != JsonValueKind.Array)
            return Task.FromResult(new ToolResult("缺少 todos 数组", true));

        var items = new List<(string Content, string Status)>();
        foreach (var t in todos.EnumerateArray())
        {
            var content = JsonArgs.OptionalString(t, "content");
            var status = JsonArgs.OptionalString(t, "status");
            if (string.IsNullOrWhiteSpace(content)) return Task.FromResult(new ToolResult("任务 content 不能为空", true));
            if (status is not ("pending" or "in_progress" or "completed" or "cancelled"))
                return Task.FromResult(new ToolResult($"非法状态: {status}", true));
            items.Add((content, status));
        }

        // 持久化到会话目录
        try
        {
            var dir = Path.Combine(context.WorkspaceRoot, ".opencode-net");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "todos.json");
            File.WriteAllText(path, JsonSerializer.Serialize(items.Select(i => new { content = i.Content, status = i.Status })));
        }
        catch { /* 持久化失败不影响模型反馈 */ }

        if (items.Count == 0) return Task.FromResult(new ToolResult("Todos cleared"));

        var parts = new List<string> { $"{items.Count(x => x.Status == "completed")}/{items.Count} completed" };
        foreach (var s in new[] { "in_progress", "pending", "cancelled" })
        {
            var c = items.Count(x => x.Status == s);
            if (c > 0) parts.Add($"{c} {s.Replace('_', ' ')}");
        }
        var active = items.Where(x => x.Status == "in_progress").Select(x => $"\"{x.Content}\"").ToList();
        var summary = $"Todos updated: {string.Join(", ", parts)}" +
                      (active.Count > 0 ? $". In progress: {string.Join(", ", active)}" : "");
        return Task.FromResult(new ToolResult(summary));
    }
}
