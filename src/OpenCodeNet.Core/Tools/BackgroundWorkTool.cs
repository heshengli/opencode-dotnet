using System.Collections.Concurrent;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev cancel.ts：取消后台工作，持有可取消的注册表。</summary>
public sealed class BackgroundWorkRegistry
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _items = new();

    public string Register(string id, CancellationTokenSource cts)
    {
        _items[id] = cts;
        return id;
    }

    public IReadOnlyList<string> Cancel(IEnumerable<string> ids)
    {
        var cancelled = new List<string>();
        foreach (var id in ids)
            if (_items.TryRemove(id, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cancelled.Add(id);
            }
        return cancelled;
    }

    public int Count => _items.Count;
}

public sealed class CancelTool : IAgentTool
{
    private readonly BackgroundWorkRegistry _registry;
    public CancelTool(BackgroundWorkRegistry? registry = null) => _registry = registry ?? new BackgroundWorkRegistry();
    public string Name => "cancel";
    public bool IsReadOnly => false;

    public string Description =>
        "按 ID 取消后台工作（来自 <background-result> 标签或启动它的调用）。被取消的任务不会发送完成通知。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "ids": { "type": "array", "minItems": 1, "items": { "type": "string" }, "description": "要取消的后台工作 ID 列表" }
      },
      "required": ["ids"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        if (!args.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            return Task.FromResult(new ToolResult("缺少 ids 数组", true));
        var list = ids.EnumerateArray().Select(x => x.ToString()).ToList();
        var cancelled = _registry.Cancel(list);
        var sb = new System.Text.StringBuilder();
        foreach (var id in list)
            sb.AppendLine(cancelled.Contains(id) ? $"Cancelled {id}." : $"Unknown or already finished: {id}.");
        return Task.FromResult(new ToolResult(sb.ToString().Trim()));
    }
}
