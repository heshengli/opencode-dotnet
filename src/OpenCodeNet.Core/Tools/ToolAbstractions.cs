using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;

namespace OpenCodeNet.Core.Tools;

public sealed record ToolResult(string Output, bool IsError = false);

public sealed class ToolContext
{
    public required string WorkspaceRoot { get; init; }
    /// <summary> durable 会话 ID（对齐 origin/dev Tool.Context.sessionID）。</summary>
    public string SessionId { get; init; } = "";
    public string Agent { get; init; } = "build";
    public string MessageId { get; init; } = "";
    public string CallId { get; init; } = "";
    /// <summary>工具进度回调（对齐 origin/dev Tool.Context.progress）。</summary>
    public Action<string>? Progress { get; init; }
    /// <summary>可选的服务注入，供 websearch/subagent 等工具使用。</summary>
    public IServiceProvider? Services { get; init; }
    /// <summary>会话元数据（含 codemodeAgent 标记，供 structured_output 校验）。</summary>
    public JsonElement? Metadata { get; init; }
}

/// <summary>一个 Agent 可调用的工具。ExecuteAsync 抛出 ArgumentException 会被循环转成错误结果回给模型。</summary>
public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    string ParametersJsonSchema { get; }

    /// <summary>只读工具在 Plan 模式和默认权限下自动放行。</summary>
    bool IsReadOnly { get; }

    Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken);
}

public sealed class ToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly List<IAgentTool> _all;

    public ToolRegistry(IEnumerable<IAgentTool> tools)
    {
        _all = tools.ToList();
        _tools = _all.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<IAgentTool> All => _all;

    public IAgentTool? Get(string name) => _tools.GetValueOrDefault(name);

    /// <summary>Plan 模式只暴露只读工具（与权限层的硬拒绝形成双重保险）。</summary>
    public IReadOnlyList<ToolSpec> Specs(AgentKind kind) =>
        _all.Where(t => kind == AgentKind.Build || t.IsReadOnly)
            .Select(t => new ToolSpec(t.Name, t.Description, t.ParametersJsonSchema))
            .ToList();
}

internal static class JsonArgs
{
    public static string RequireString(JsonElement args, string name)
    {
        var value = OptionalString(args, name);
        if (string.IsNullOrEmpty(value))
            throw new ArgumentException($"缺少必填字符串参数 '{name}'");
        return value;
    }

    public static string? OptionalString(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String)
            return null;
        return v.GetString();
    }

    public static int? OptionalInt(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    public static bool OptionalBool(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return false;
        return v.ValueKind == JsonValueKind.True ||
               (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b);
    }
}

/// <summary>把工具参数提炼成权限判断用的"指纹"：bash 是命令，文件工具是路径，搜索工具是模式。</summary>
public static class ToolInputs
{
    public static string Fingerprint(string toolName, JsonElement args)
    {
        string? Pick(string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        var fp = toolName.ToLowerInvariant() switch
        {
            "bash" => Pick("command"),
            "read" or "write" or "edit" => Pick("path"),
            "glob" or "grep" => Pick("pattern"),
            "patch" => Truncate(Pick("patch") ?? "", 120),
            "filediff" => $"{Pick("path1")} vs {Pick("path2")}",
            "skill" => Pick("id"),
            "websearch" or "webfetch" => Pick("query") ?? Pick("url"),
            "generate_image" or "generate_video" => Pick("model") ?? Truncate(Pick("prompt") ?? "", 120),
            "subagent" => Pick("agent") ?? Pick("sessionID"),
            "list_mcp_resources" or "list_mcp_events" => Pick("server") ?? "all",
            "read_mcp_resource" => $"{Pick("server")}:{Pick("uri")}",
            "opencode.rename" or "opencode.session.move" or "opencode.worktree_create" or
            "opencode.worktree_list" or "opencode.worktree_remove" or "opencode.models" or
            "opencode.session.create" or "opencode.session.prompt" => Truncate(args.GetRawText(), 120),
            "machine.list" or "machine.unforward" => Pick("id") ?? "all",
            "machine.copy" or "machine.move" => $"{Pick("from")} -> {Pick("to")}",
            "machine.forward" => Truncate(args.GetRawText(), 120),
            "todowrite" => "todos",
            "structured_output" => Truncate(args.GetRawText(), 160),
            _ => null,
        };
        return fp ?? Truncate(args.GetRawText(), 160);
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
