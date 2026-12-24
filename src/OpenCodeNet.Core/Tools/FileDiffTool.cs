using System.Text.Json;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev file-diff：使用 DiffPlex 生成统一/并排差异。</summary>
public sealed class FileDiffTool : IAgentTool
{
    public string Name => "filediff";
    public bool IsReadOnly => true;

    public string Description =>
        "比较两个文件或两段文本的差异，返回统一 diff。用于核对修改前后内容。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "path1": { "type": "string", "description": "第一个文件路径（相对工作区）" },
        "path2": { "type": "string", "description": "第二个文件路径（相对工作区）" },
        "oldText": { "type": "string", "description": "直接比较的旧文本" },
        "newText": { "type": "string", "description": "直接比较的新文本" },
        "context": { "type": "integer", "description": "上下文行数，默认 3" }
      },
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var p1 = JsonArgs.OptionalString(args, "path1");
        var p2 = JsonArgs.OptionalString(args, "path2");
        string oldText, newText;
        if (p1 is not null && p2 is not null)
        {
            var f1 = WorkspacePaths.Resolve(context.WorkspaceRoot, p1);
            var f2 = WorkspacePaths.Resolve(context.WorkspaceRoot, p2);
            if (!File.Exists(f1) || !File.Exists(f2))
                return Task.FromResult(new ToolResult("文件不存在", true));
            oldText = File.ReadAllText(f1);
            newText = File.ReadAllText(f2);
        }
        else
        {
            oldText = JsonArgs.OptionalString(args, "oldText") ?? "";
            newText = JsonArgs.OptionalString(args, "newText") ?? "";
        }
        var ctxLines = Math.Clamp(JsonArgs.OptionalInt(args, "context") ?? 3, 0, 20);

        var diff = InlineDiffBuilder.Diff(oldText, newText, ignoreWhiteSpace: false, ignoreCase: false);
        if (!diff.HasDifferences) return Task.FromResult(new ToolResult("(无差异)"));

        var lines = diff.Lines.ToList();
        var show = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Type == ChangeType.Unchanged) continue;
            for (var k = Math.Max(0, i - ctxLines); k <= Math.Min(lines.Count - 1, i + ctxLines); k++)
                show[k] = true;
        }

        var sb = new System.Text.StringBuilder();
        var oldNo = 1; var newNo = 1;
        var lastSkipped = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var prefix = line.Type switch { ChangeType.Inserted => "+", ChangeType.Deleted => "-", _ => " " };
            if (line.Type == ChangeType.Inserted) newNo++;
            else if (line.Type == ChangeType.Deleted) oldNo++;
            else { oldNo++; newNo++; }

            if (!show[i]) { lastSkipped = true; continue; }
            if (lastSkipped) { sb.AppendLine("  ..."); lastSkipped = false; }
            var no = line.Type switch
            {
                ChangeType.Inserted => newNo.ToString(),
                ChangeType.Deleted => oldNo.ToString(),
                _ => $"{oldNo}/{newNo}"
            };
            sb.Append(prefix).Append(' ').Append(no.PadLeft(8)).Append(" | ").AppendLine(line.Text);
        }
        return Task.FromResult(new ToolResult(sb.ToString()));
    }
}
