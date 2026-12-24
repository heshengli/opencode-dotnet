using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev packages/core/src/tool/patch.txt 的补丁格式（Add/Update/Move/Delete File）。</summary>
public sealed class PatchTool : IAgentTool
{
    public string Name => "patch";
    public bool IsReadOnly => false;

    public string Description =>
        "用补丁批量编辑文件。格式：*** Begin Patch / *** Add File: <path> / *** Update File: <path> / *** Delete File: <path> / *** Move to: <path> / @@ / -旧行 / +新行 / *** End Patch。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "patch": { "type": "string", "description": "完整补丁文本，包含 Add/Update/Delete 操作" }
      },
      "required": ["patch"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var text = JsonArgs.RequireString(args, "patch");
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var i = 0;
        if (i >= lines.Length || lines[i].Trim() != "*** Begin Patch")
            return Task.FromResult(new ToolResult("补丁必须以 *** Begin Patch 开头", true));
        i++;

        var changes = new List<string>();
        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.Trim() == "*** End Patch") break;
            if (line.StartsWith("*** Add File: "))
            {
                var rel = line["*** Add File: ".Length..].Trim();
                var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
                var body = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].StartsWith("*** "))
                {
                    var l = lines[i];
                    if (!l.StartsWith('+')) return Task.FromResult(new ToolResult($"Add File {rel} 的每行必须以 + 开头", true));
                    body.AppendLine(l[1..]);
                    i++;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, body.ToString());
                changes.Add($"Added {rel}");
            }
            else if (line.StartsWith("*** Delete File: "))
            {
                var rel = line["*** Delete File: ".Length..].Trim();
                var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
                if (!File.Exists(full)) return Task.FromResult(new ToolResult($"文件不存在: {rel}", true));
                File.Delete(full);
                changes.Add($"Deleted {rel}");
                i++;
            }
            else if (line.StartsWith("*** Update File: "))
            {
                var rel = line["*** Update File: ".Length..].Trim();
                var full = WorkspacePaths.Resolve(context.WorkspaceRoot, rel);
                if (!File.Exists(full)) return Task.FromResult(new ToolResult($"文件不存在: {rel}", true));
                var content = File.ReadAllText(full).Replace("\r\n", "\n");
                var srcLines = content.Split('\n');
                i++;
                string? moveTo = null;
                if (i < lines.Length && lines[i].StartsWith("*** Move to: "))
                {
                    moveTo = lines[i]["*** Move to: ".Length..].Trim();
                    i++;
                }
                var hunks = new List<(string? Anchor, List<(char Kind, string Text)> Ops)>();
                while (i < lines.Length && (!lines[i].StartsWith("*** ") || lines[i].StartsWith("*** Move to: ")))
                {
                    var l = lines[i];
                    if (l.StartsWith("*** Move to: "))
                    {
                        moveTo = l["*** Move to: ".Length..].Trim();
                        i++;
                        break;
                    }
                    if (l.StartsWith("@@"))
                    {
                        hunks.Add((l[2..].Trim(), []));
                    }
                    else if (l.StartsWith(' ') || l.StartsWith('-') || l.StartsWith('+'))
                    {
                        if (hunks.Count == 0) hunks.Add((null, []));
                        var kind = l[0];
                        var txt = l.Length > 1 ? l[1..] : "";
                        hunks[^1].Ops.Add((kind, txt));
                    }
                    else if (l.Length == 0)
                    {
                        if (hunks.Count > 0) hunks[^1].Ops.Add((' ', ""));
                    }
                    i++;
                }
                var result = ApplyHunks(srcLines, hunks, out var err);
                if (err is not null) return Task.FromResult(new ToolResult($"Update {rel} 失败: {err}", true));
                var dest = moveTo is null ? full : WorkspacePaths.Resolve(context.WorkspaceRoot, moveTo);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllText(dest, string.Join("\n", result));
                if (moveTo is not null && dest != full) File.Delete(full);
                changes.Add(moveTo is null ? $"Updated {rel}" : $"Moved {rel} -> {moveTo}");
            }
            else
            {
                i++;
            }
        }
        if (changes.Count == 0) return Task.FromResult(new ToolResult("补丁未包含任何有效操作", true));
        return Task.FromResult(new ToolResult(string.Join("\n", changes)));
    }

    private static List<string> ApplyHunks(string[] src, List<(string? Anchor, List<(char Kind, string Text)> Ops)> hunks, out string? error)
    {
        error = null;
        var output = new List<string>(src);
        foreach (var (anchor, ops) in hunks)
        {
            var start = 0;
            if (!string.IsNullOrEmpty(anchor))
            {
                var idx = output.FindIndex(l => l.Contains(anchor, StringComparison.Ordinal));
                if (idx < 0) { error = $"找不到锚点 '{anchor}'"; return output; }
                start = idx;
            }
            // 收集本 hunk 的上下文/删除序列，定位匹配窗口
            var oldSeq = ops.Where(o => o.Kind is ' ' or '-').Select(o => o.Text).ToList();
            int pos = anchor is null ? start : start;
            if (oldSeq.Count > 0)
            {
                var found = -1;
                for (var k = pos; k <= output.Count - oldSeq.Count; k++)
                {
                    var match = true;
                    for (var m = 0; m < oldSeq.Count; m++)
                        if (output[k + m] != oldSeq[m]) { match = false; break; }
                    if (match) { found = k; break; }
                }
                if (found < 0) { error = "找不到匹配的上下文行"; return output; }
                pos = found;
            }
            output.RemoveRange(pos, oldSeq.Count);
            var ins = ops.Where(o => o.Kind is ' ' or '+').Select(o => o.Text).ToList();
            output.InsertRange(pos, ins);
        }
        return output;
    }
}
