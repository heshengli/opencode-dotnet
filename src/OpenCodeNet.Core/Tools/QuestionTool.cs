using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev packages/core/src/tool/plugin/question.ts：向用户提出结构化选择题。</summary>
public sealed class QuestionTool : IAgentTool
{
    public string Name => "question";
    public bool IsReadOnly => true;

    public string Description =>
        "向用户提出一个或若干个选择题，等待用户选择后再继续。用于需求澄清、方案确认。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "questions": {
          "type": "array",
          "minItems": 1,
          "description": "问题列表",
          "items": {
            "type": "object",
            "properties": {
              "question": { "type": "string", "description": "问题内容" },
              "header": { "type": "string", "description": "简短标签（≤12 字符）" },
              "options": {
                "type": "array",
                "items": {
                  "type": "object",
                  "properties": {
                    "label": { "type": "string" },
                    "description": { "type": "string" }
                  },
                  "required": ["label"]
                }
              },
              "multiple": { "type": "boolean", "description": "是否允许多选" }
            },
            "required": ["question", "options"]
          }
        }
      },
      "required": ["questions"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        if (!args.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array || qs.GetArrayLength() == 0)
            return Task.FromResult(new ToolResult("questions 不能为空", true));

        var sb = new System.Text.StringBuilder("请回答以下问题：\n");
        var n = 1;
        foreach (var q in qs.EnumerateArray())
        {
            var text = JsonArgs.OptionalString(q, "question") ?? "(无题目)";
            sb.Append(n++).Append(". ").AppendLine(text);
            if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
            {
                var oi = 0;
                foreach (var o in opts.EnumerateArray())
                {
                    var label = JsonArgs.OptionalString(o, "label") ?? "";
                    var desc = JsonArgs.OptionalString(o, "description");
                    sb.Append("   ").Append((char)('A' + oi++)).Append(". ").Append(label);
                    if (!string.IsNullOrWhiteSpace(desc)) sb.Append(" — ").Append(desc);
                    sb.AppendLine();
                }
            }
        }
        // 无 UI 交互通道时，把问题结构化返回给模型/上层，不阻塞执行
        return Task.FromResult(new ToolResult(sb.ToString().Trim()));
    }
}
