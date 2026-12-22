using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

public sealed class ReadTool : IAgentTool
{
    public string Name => "read";
    public bool IsReadOnly => true;

    public string Description =>
        "读取工作区内的文本文件，返回带行号的内容。用 offset/limit 分片读取大文件；不要用它读二进制文件。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "path":   { "type": "string",  "description": "相对工作区的文件路径，例如 src/Program.cs" },
        "offset": { "type": "integer", "description": "起始行号（从 1 开始），可选" },
        "limit":  { "type": "integer", "description": "最多读取行数，默认 400，最大 2000" }
      },
      "required": ["path"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var rel = JsonArgs.RequireString(args, "path");
        var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
        if (!File.Exists(full)) return new ToolResult($"文件不存在: {rel}", true);

        var info = new FileInfo(full);
        if (info.Length > 2 * 1024 * 1024) return new ToolResult($"文件过大（{info.Length / 1024} KB），请用 grep 或 offset/limit 分片读取。", true);

        var offset = Math.Max(1, JsonArgs.OptionalInt(args, "offset") ?? 1);
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 400, 1, 2000);
        var lines = await File.ReadAllLinesAsync(full, cancellationToken);
        if (lines.Any(l => l.Contains('\0')))
            return new ToolResult("检测到二进制内容，拒绝读取。", true);

        if (lines.Length == 0) return new ToolResult("(空文件)");
        if (offset > lines.Length) return new ToolResult($"(文件共 {lines.Length} 行，offset={offset} 超出范围)", true);

        var start = offset - 1;
        var end = Math.Min(lines.Length, start + limit);
        var sb = new StringBuilder();
        for (var i = start; i < end; i++)
            sb.Append((i + 1).ToString().PadLeft(5)).Append("| ").AppendLine(lines[i]);
        if (end < lines.Length)
            sb.AppendLine($"... (还有 {lines.Length - end} 行，使用 offset={end + 1} 继续读取)");

        return new ToolResult(sb.ToString());
    }
}
