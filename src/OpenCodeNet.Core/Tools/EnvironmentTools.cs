using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev cd.ts：查询/切换会话工作目录（null 重置为默认）。</summary>
public sealed class CdTool : IAgentTool
{
    private readonly MutableValue<string>? _customCwd;

    public CdTool(string defaultRoot = "", MutableValue<string>? cwd = null)
    {
        _customCwd = cwd;
    }

    public string Name => "cd";
    public bool IsReadOnly => false;
    public string CurrentDirectory => _customCwd?.Value ?? "";

    public string Description =>
        "查看或切换当前会话的工作目录。传 path 切换（绝对/相对/~/ 路径），传 null 重置为默认工作区。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "path": { "type": ["string", "null"], "description": "目标目录；null 表示重置为会话默认目录" }
      },
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var cwd = _customCwd ?? new MutableValue<string>(context.WorkspaceRoot);
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.Null)
        {
            cwd.Value = context.WorkspaceRoot;
            return Task.FromResult(new ToolResult($"cwd: {cwd.Value}"));
        }
        var path = JsonArgs.OptionalString(args, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(new ToolResult($"cwd: {cwd.Value}"));

        var expanded = path.StartsWith('~')
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('/', '\\'))
            : path;
        var full = Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(cwd.Value, expanded));
        if (!Directory.Exists(full)) return Task.FromResult(new ToolResult($"目录不存在: {full}", true));
        cwd.Value = full;
        return Task.FromResult(new ToolResult($"cwd: {full}"));
    }
}

/// <summary>轻量可变状态，供本地工具共享。</summary>
public sealed class MutableValue<T>(T initial)
{
    public T Value { get; set; } = initial;
}

/// <summary>对齐 origin/dev classify.ts：把文本/JSON 内容归类到给定标签集合。</summary>
public sealed class ClassifyTool : IAgentTool
{
    public string Name => "classify";
    public bool IsReadOnly => true;

    public string Description =>
        "按关键词启发式把一段文本或 JSON 归类到给定标签之一，返回最匹配的标签与置信理由。用于结构化分流。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "input": { "type": "string", "description": "待分类的文本或 JSON" },
        "labels": { "type": "array", "items": { "type": "string" }, "description": "候选标签列表" }
      },
      "required": ["input", "labels"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var input = JsonArgs.RequireString(args, "input");
        if (!args.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
            return Task.FromResult(new ToolResult("缺少 labels 数组", true));
        var candidates = labels.EnumerateArray().Select(x => x.ToString()).Where(x => x.Length > 0).ToList();
        if (candidates.Count == 0) return Task.FromResult(new ToolResult("labels 不能为空", true));

        var best = candidates
            .Select(label => (Label: label, Score: input.Split(' ', '\n', '\t', ',', '.', ':', '"', '{', '}')
                .Count(w => w.Equals(label, StringComparison.OrdinalIgnoreCase) ||
                            w.Contains(label, StringComparison.OrdinalIgnoreCase) ||
                            label.Contains(w, StringComparison.OrdinalIgnoreCase) && w.Length > 1)))
            .OrderByDescending(x => x.Score).First();
        return Task.FromResult(new ToolResult(best.Score > 0
            ? $"label: {best.Label} (matched {best.Score} terms)"
            : $"label: {candidates[0]} (no keyword match; defaulted)"));
    }
}
