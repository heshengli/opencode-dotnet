using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev packages/core/src/tool/plugin/skill.ts：加载技能说明（SKILL.md）。</summary>
public sealed class SkillTool : IAgentTool
{
    public string Name => "skill";
    public bool IsReadOnly => true;

    public string Description =>
        "按 ID 加载一个可用技能的说明文档（SKILL.md），获取专门的工作流程与领域知识。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "id": { "type": "string", "description": "技能 ID，例如 skill 名称" }
      },
      "required": ["id"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var id = JsonArgs.RequireString(args, "id");
        if (id.Contains('/') || id.Contains('\\') || id.Contains(".."))
            return Task.FromResult(new ToolResult("非法技能 ID", true));

        var candidates = new[]
        {
            Path.Combine(context.WorkspaceRoot, ".opencode-net", "skills", id, "SKILL.md"),
            Path.Combine(context.WorkspaceRoot, ".claude", "skills", id, "SKILL.md"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".opencode", "skills", id, "SKILL.md"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills", id, "SKILL.md"),
        };
        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            var content = File.ReadAllText(path);
            return Task.FromResult(new ToolResult($"# Skill: {id}\n\n{content[..Math.Min(content.Length, 32000)]}"));
        }
        return Task.FromResult(new ToolResult($"未找到技能 '{id}'。可用技能目录：.opencode-net/skills/{{id}}/SKILL.md", true));
    }
}
