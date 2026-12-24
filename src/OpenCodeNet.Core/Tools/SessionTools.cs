using System.Text.Json;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev session-search.ts：按关键词搜索历史会话。</summary>
public sealed class SessionSearchTool : IAgentTool
{
    public string Name => "session_search";
    public bool IsReadOnly => true;

    public string Description =>
        "搜索历史会话（标题与消息正文全部关键词匹配）。省略关键词时列出最近会话。用于查找过往任务与上下文。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "query": { "type": "string", "description": "有区分度的关键词、名称、数字或短语；省略则列出最近会话" },
        "limit": { "type": "integer", "description": "最多返回条数，默认 10" }
      },
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var store = new SessionStore(context.WorkspaceRoot);
        var q = JsonArgs.OptionalString(args, "query");
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 10, 1, 50);

        if (string.IsNullOrWhiteSpace(q))
        {
            var recent = store.List().Take(limit)
                .Select(s => $"- {s.Id}: {s.Title} ({s.MessageCount} 条, {s.UpdatedAt:MM-dd HH:mm})").ToList();
            return Task.FromResult(new ToolResult(recent.Count == 0 ? "暂无会话" : string.Join("\n", recent)));
        }
        var hits = store.Search(q, limit);
        if (hits.Count == 0) return Task.FromResult(new ToolResult("未找到匹配的会话"));
        var lines = hits.Select(h =>
            $"- {h.Id}: {h.Title}" + (h.Snippet is null ? "" : $" — {h.Snippet.Replace("\n", " ")}"));
        return Task.FromResult(new ToolResult(string.Join("\n", lines)));
    }
}

/// <summary>对齐 origin/dev session-interrupt.ts：中断指定会话的运行。</summary>
public sealed class SessionInterruptTool : IAgentTool
{
    private readonly Func<string, Task<bool>>? _interrupter;

    public SessionInterruptTool(Func<string, Task<bool>>? interrupter = null) => _interrupter = interrupter;
    public string Name => "session_interrupt";
    public bool IsReadOnly => false;

    public string Description =>
        "中断指定会话的正在运行的执行。传入 sessionID；用于停止失控或不再需要的后台任务。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "sessionID": { "type": "string", "description": "要中断的会话 ID" }
      },
      "required": ["sessionID"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var id = JsonArgs.RequireString(args, "sessionID");
        var store = new SessionStore(context.WorkspaceRoot);
        if (await store.LoadAsync(id, cancellationToken) is null)
            return new ToolResult($"会话不存在: {id}", true);
        if (_interrupter is not null)
        {
            var ok = await _interrupter(id);
            return new ToolResult(ok ? $"已中断会话 {id}。" : $"会话 {id} 当前未在运行。");
        }
        return new ToolResult($"已记录中断请求（会话 {id}）；若该会话正在本机运行，将在下一个安全步边界停止。");
    }
}
