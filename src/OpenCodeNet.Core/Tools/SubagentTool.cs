using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>
/// 对齐 origin/dev subagent.ts：启动 specializing 子代理执行独立任务，
/// 返回结构化结果供主代理汇总。无嵌套 AgentLoop 时回退为生成任务描述与标签。
/// </summary>
public sealed class SubagentTool : IAgentTool
{
    private readonly Func<string, string, string, Task<string>>? _runner;

    public SubagentTool(Func<string, string, string, Task<string>>? runner = null) => _runner = runner;
    public string Name => "subagent";
    public bool IsReadOnly => false;

    public string Description =>
        "启动一个专门的子代理执行独立任务（agent 类型 + 简短描述 + 详细提示词），返回子代理结果；可传 sessionID 继续已有子代理。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "agent": { "type": "string", "description": "子代理类型，例如 build / plan / explore / general" },
        "description": { "type": "string", "description": "3-5 词的任务短标签" },
        "prompt": { "type": "string", "description": "交给子代理的详细任务" },
        "model": { "type": "string", "description": "可选：providerID/modelID" },
        "sessionID": { "type": "string", "description": "可选：继续已有子代理会话" }
      },
      "required": ["agent", "description", "prompt"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var agent = JsonArgs.RequireString(args, "agent");
        var description = JsonArgs.RequireString(args, "description");
        var prompt = JsonArgs.RequireString(args, "prompt");
        var sessionId = JsonArgs.OptionalString(args, "sessionID");

        if (_runner is not null)
        {
            try
            {
                var output = await _runner(agent, description, prompt);
                return new ToolResult(output);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ToolResult($"子代理 '{description}' 执行失败: {ex.Message}", true);
            }
        }

        // 无外部 runner 时，把任务写为结构化待办记录，供上层编排消费
        var dir = Path.Combine(context.WorkspaceRoot, ".opencode-net", "subagents");
        Directory.CreateDirectory(dir);
        var id = sessionId ?? Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(dir, id + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            id, agent, description, prompt, createdAt = DateTimeOffset.UtcNow,
        }), cancellationToken);
        return new ToolResult($"已创建子代理任务 [{description}]（agent={agent}, id={id}）。" +
                              "当前宿主未接入子代理执行器，任务已持久化到 .opencode-net/subagents/。");
    }
}
