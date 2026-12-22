using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

public sealed class EditTool : IAgentTool
{
    public string Name => "edit";
    public bool IsReadOnly => false;

    public string Description =>
        "精确替换文件中的一段文本。old_string 必须与文件内容逐字符匹配；默认要求唯一匹配（多处匹配需提供更多上下文，或设 replace_all=true）。修改前先用 read 确认原文。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "path":        { "type": "string",  "description": "相对工作区的文件路径" },
        "old_string":  { "type": "string",  "description": "要被替换的原文（必须精确匹配）" },
        "new_string":  { "type": "string",  "description": "替换后的新文本" },
        "replace_all": { "type": "boolean", "description": "是否替换全部匹配，默认 false" }
      },
      "required": ["path", "old_string", "new_string"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var rel = JsonArgs.RequireString(args, "path");
        var oldStr = JsonArgs.RequireString(args, "old_string");
        var newStr = JsonArgs.RequireString(args, "new_string");
        var replaceAll = JsonArgs.OptionalBool(args, "replace_all");

        var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
        if (!File.Exists(full)) return new ToolResult($"文件不存在: {rel}", true);
        if (oldStr == newStr) return new ToolResult("old_string 与 new_string 相同，无需修改。", true);

        var content = await File.ReadAllTextAsync(full, cancellationToken);
        var count = CountOccurrences(content, oldStr);
        if (count == 0) return new ToolResult($"未找到 old_string（{rel}）。请先 read 文件确认原文（注意缩进与换行）。", true);
        if (count > 1 && !replaceAll)
            return new ToolResult($"old_string 在 {rel} 中出现了 {count} 次。请提供更长的上下文使其唯一，或设置 replace_all=true。", true);

        var replaced = replaceAll ? content.Replace(oldStr, newStr, StringComparison.Ordinal) : ReplaceFirst(content, oldStr, newStr);
        await File.WriteAllTextAsync(full, replaced, new UTF8Encoding(false), cancellationToken);
        return new ToolResult($"Edited {WorkspacePaths.Relative(context.WorkspaceRoot, full)}: replaced {(replaceAll ? count : 1)} occurrence(s)");
    }

    private static int CountOccurrences(string content, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string ReplaceFirst(string content, string oldStr, string newStr)
    {
        var index = content.IndexOf(oldStr, StringComparison.Ordinal);
        return content[..index] + newStr + content[(index + oldStr.Length)..];
    }
}
