using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

public sealed class WriteTool : IAgentTool
{
    public string Name => "write";
    public bool IsReadOnly => false;

    public string Description =>
        "写入/覆盖文件（自动创建父目录）。新建文件用 write；修改已有文件的小段内容请优先用 edit，避免整文件重写。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "path":    { "type": "string", "description": "相对工作区的文件路径" },
        "content": { "type": "string", "description": "要写入的完整文件内容" }
      },
      "required": ["path", "content"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var rel = JsonArgs.RequireString(args, "path");
        var content = JsonArgs.RequireString(args, "content");
        var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var existed = File.Exists(full);
        await File.WriteAllTextAsync(full, content, new UTF8Encoding(false), cancellationToken);
        var action = existed ? "Overwrote" : "Created";
        return new ToolResult($"{action} {WorkspacePaths.Relative(context.WorkspaceRoot, full)} ({content.Length} chars)");
    }
}
