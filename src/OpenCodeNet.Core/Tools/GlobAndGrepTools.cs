using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

public sealed class GlobTool : IAgentTool
{
    public string Name => "glob";
    public bool IsReadOnly => true;

    public string Description =>
        "按 glob 模式查找文件，按修改时间倒序返回相对路径。* 不跨目录，** 跨目录（如 **/*.cs、src/**/*.ts）。自动跳过 .git、node_modules、bin、obj 等目录。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "pattern": { "type": "string",  "description": "glob 模式，例如 **/*.cs" },
        "path":    { "type": "string",  "description": "可选，限定搜索的子目录" },
        "limit":   { "type": "integer", "description": "最多返回数量，默认 100" }
      },
      "required": ["pattern"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var pattern = JsonArgs.RequireString(args, "pattern");
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 100, 1, 1000);
        var baseDir = WorkspacePaths.Resolve(context.WorkspaceRoot, JsonArgs.OptionalString(args, "path"));
        if (!Directory.Exists(baseDir)) return Task.FromResult(new ToolResult($"目录不存在: {JsonArgs.OptionalString(args, "path")}", true));

        var regex = GlobMatcher.ToRegex(pattern);
        var matches = new List<string>();
        foreach (var file in FileWalker.EnumerateFiles(baseDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = WorkspacePaths.Relative(context.WorkspaceRoot, file);
            if (regex.IsMatch(rel)) matches.Add(file);
        }

        if (matches.Count == 0) return Task.FromResult(new ToolResult($"没有匹配 {pattern} 的文件"));

        var lines = matches
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(limit)
            .Select(f => WorkspacePaths.Relative(context.WorkspaceRoot, f))
            .ToList();
        var suffix = matches.Count > limit ? $"\n... (共 {matches.Count} 个匹配，仅显示前 {limit} 个)" : "";
        return Task.FromResult(new ToolResult(string.Join('\n', lines) + suffix));
    }
}

public sealed class GrepTool : IAgentTool
{
    public string Name => "grep";
    public bool IsReadOnly => true;

    public string Description =>
        "在文件内容中按正则搜索，返回 路径:行号: 内容。可用 path 限定目录/文件，include 限定文件（如 *.cs 或 src/**/*.cs）。默认最多返回 100 条。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "pattern": { "type": "string", "description": "正则表达式（.NET 语法）" },
        "path":    { "type": "string", "description": "可选，搜索的子目录或文件" },
        "include": { "type": "string", "description": "可选，文件名或路径 glob 过滤，如 *.cs" },
        "limit":   { "type": "integer", "description": "最多匹配数，默认 100" }
      },
      "required": ["pattern"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var pattern = JsonArgs.RequireString(args, "pattern");
        var include = JsonArgs.OptionalString(args, "include");
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 100, 1, 1000);

        System.Text.RegularExpressions.Regex regex;
        try
        {
            regex = new System.Text.RegularExpressions.Regex(pattern,
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return new ToolResult($"非法正则表达式: {ex.Message}", true);
        }

        var target = WorkspacePaths.Resolve(context.WorkspaceRoot, JsonArgs.OptionalString(args, "path"));
        var files = File.Exists(target)
            ? new List<string> { target }
            : FileWalker.EnumerateFiles(target).ToList();

        var includeRegex = string.IsNullOrWhiteSpace(include) ? null : GlobMatcher.ToRegex(include);
        var results = new List<string>();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (includeRegex is not null)
            {
                var rel = WorkspacePaths.Relative(context.WorkspaceRoot, file);
                var candidate = include!.Contains('/') ? rel : Path.GetFileName(file);
                if (!includeRegex.IsMatch(candidate)) continue;
            }
            if (new FileInfo(file).Length > 1024 * 1024) continue;

            try
            {
                var lines = await File.ReadAllLinesAsync(file, cancellationToken);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Contains('\0')) break; // 二进制，跳过整个文件
                    if (!regex.IsMatch(line)) continue;
                    var rel = WorkspacePaths.Relative(context.WorkspaceRoot, file);
                    var text = line.Trim();
                    if (text.Length > 240) text = text[..240] + "…";
                    results.Add($"{rel}:{i + 1}: {text}");
                    if (results.Count >= limit) goto Done;
                }
            }
            catch (IOException) { /* 跳过读失败的文件 */ }
            catch (UnauthorizedAccessException) { }
        }

    Done:
        if (results.Count == 0) return new ToolResult($"没有匹配 {pattern} 的内容");
        var suffix = results.Count >= limit ? $"\n... (已截断到前 {limit} 条)" : "";
        return new ToolResult(string.Join('\n', results) + suffix);
    }
}

internal static class FileWalker
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", ".opencode-net", "dist", "out", "target",
    };

    public static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (Directory.Exists(entry))
                {
                    if (!SkippedDirs.Contains(Path.GetFileName(entry))) stack.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }
}
