using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;

namespace OpenCodeNet.Core.Acp;

/// <summary>ACP PermissionOption.kind（对齐 @agentclientprotocol/sdk）。</summary>
public static class AcpPermissionOptionKind
{
    public const string AllowOnce = "allow_once";
    public const string AllowAlways = "allow_always";
    public const string RejectOnce = "reject_once";
    public const string RejectAlways = "reject_always";
}

public sealed record AcpPermissionOption(string OptionId, string Kind, string Name);

public sealed record AcpPermissionResult(string Outcome, string? OptionId = null)
{
    public bool IsSelected => Outcome == "selected";
    public bool Allows => IsSelected && (OptionId == "once" || OptionId == "always");
    public bool Persists => IsSelected && OptionId == "always";
}

/// <summary>
/// 把 OpenCodeNet 权限询问映射为 ACP <c>session/request_permission</c> 双向请求，
/// 并按客户端选项回填 <see cref="PermissionDecision"/>。
/// 对齐 packages/cli/src/acp/permission.ts 与 packages/cli/src/acp/tool.ts。
/// </summary>
public static class AcpPermissionBridge
{
    public static readonly IReadOnlyList<AcpPermissionOption> StandardOptions =
    [
        new("once", AcpPermissionOptionKind.AllowOnce, "Allow once"),
        new("always", AcpPermissionOptionKind.AllowAlways, "Always allow"),
        new("reject", AcpPermissionOptionKind.RejectOnce, "Reject"),
    ];

    /// <summary>当权限询问无法保存规则（如服务账号、无 rule store）时，不提供 "Always allow"。</summary>
    public static IReadOnlyList<AcpPermissionOption> OptionsFor(bool canSave = true) =>
        canSave ? StandardOptions : StandardOptions.Where(o => o.Kind != AcpPermissionOptionKind.AllowAlways).ToArray();

    private static readonly Dictionary<string, string> V1Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bash"] = "shell",
        ["filepath"] = "read",
        ["task"] = "subagent",
        ["apply_patch"] = "patch",
    };

    public static string CanonicalName(string toolName)
    {
        var name = toolName.ToLowerInvariant();
        return V1Aliases.TryGetValue(name, out var alias) ? alias : name;
    }

    public static string? StringValue(IReadOnlyDictionary<string, object?>? input, string key) =>
        input is not null && input.TryGetValue(key, out var v) && v is string s ? s : null;

    public static string? FilePath(IReadOnlyDictionary<string, object?>? input) =>
        StringValue(input, "path") ?? StringValue(input, "filePath");

    public static string AbsolutePath(string path, string cwd)
    {
        if (string.IsNullOrEmpty(path)) return cwd;
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(cwd, path));
    }

    /// <summary>对齐 tool.ts 的 toLocations：按工具名从输入推导 ACP ToolCallLocation 列表。</summary>
    public static IReadOnlyList<string> ToLocations(string toolName, IReadOnlyDictionary<string, object?>? input, string cwd)
    {
        var paths = new List<string>();
        switch (CanonicalName(toolName))
        {
            case "shell":
                paths.Add(StringValue(input, "workdir") ?? StringValue(input, "cwd") ?? cwd);
                break;
            case "read":
            case "edit":
            case "write":
                if (FilePath(input) is { } f) paths.Add(f);
                break;
            case "patch":
                if (StringValue(input, "patchText") is { } patchText)
                    foreach (var line in patchText.Split('\n'))
                    {
                        if (line.StartsWith("*** Add File: ") || line.StartsWith("*** Delete File: ") ||
                            line.StartsWith("*** Update File: "))
                            paths.Add(line["*** ".Length..].Split('\n')[0].Trim());
                        else if (line.StartsWith("*** Move to: ") && paths.Count > 0)
                            paths.Add(line["*** Move to: ".Length..].Trim());
                    }
                break;
            case "external_directory":
                if (StringValue(input, "filepath") is { } ed) paths.Add(ed);
                break;
            case "grep":
            case "glob":
            case "context":
                if (StringValue(input, "path") is { } p) paths.Add(p);
                break;
        }
        return paths
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => AbsolutePath(p, cwd))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static readonly HashSet<string> PathActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "read", "edit", "external_directory",
    };

    /// <summary>对齐 permission.ts 的 permissionLocations：路径类权限在输入无路径时回退到 resources。</summary>
    public static IReadOnlyList<string> PermissionLocations(
        string toolName, IReadOnlyDictionary<string, object?>? input,
        IReadOnlyList<string>? resources, string cwd)
    {
        var locations = ToLocations(toolName, input, cwd);
        if (locations.Count > 0 || !PathActions.Contains(toolName)) return locations;
        var paths = (resources ?? [])
            .Select(r => r.EndsWith("/*", StringComparison.Ordinal) ? r[..^2] : r)
            .Where(p => !string.IsNullOrEmpty(p) && !p.Contains('*') && !p.Contains('?'))
            .Select(p => AbsolutePath(p, cwd));
        return paths.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>对齐 permission.ts 的 permissionTitle。</summary>
    public static string? PermissionTitle(
        string toolName, IReadOnlyDictionary<string, object?>? input, int previewCount = 0)
    {
        if (previewCount > 1) return $"{previewCount} files";
        switch (CanonicalName(toolName))
        {
            case "external_directory":
                return StringValue(input, "description") ?? StringValue(input, "command") ?? StringValue(input, "parentDir");
            case "webfetch":
                return StringValue(input, "url");
            case "websearch":
                return StringValue(input, "query");
            case "grep":
            case "glob":
                return StringValue(input, "pattern");
            case "read":
            case "edit":
            case "write":
            case "patch":
                return FilePath(input);
            default:
                return null;
        }
    }

    /// <summary>构造 ACP session/request_permission 请求参数。</summary>
    public static object BuildRequest(
        string clientSessionId, string toolCallId, string toolName,
        IReadOnlyDictionary<string, object?>? input,
        string? message = null, IReadOnlyList<string>? resources = null,
        string cwd = ".", bool canSave = true, IReadOnlyList<object>? content = null,
        int previewCount = 0)
    {
        var title = PermissionTitle(toolName, input, previewCount);
        var locations = PermissionLocations(toolName, input, resources, cwd);
        var blocks = new List<object>();
        if (!string.IsNullOrEmpty(message))
            blocks.Add(new { type = "content", content = new { type = "text", text = message } });
        if (content is not null) blocks.AddRange(content);

        var toolCall = new Dictionary<string, object?>
        {
            ["toolCallId"] = toolCallId,
            ["name"] = toolName,
            ["title"] = title,
            ["kind"] = ToolKind(toolName),
            ["status"] = "in_progress",
            ["rawInput"] = input,
            ["locations"] = locations.Select(p => new { path = p }).ToArray(),
        };
        if (blocks.Count > 0) toolCall["content"] = blocks;

        return new
        {
            sessionId = clientSessionId,
            toolCall,
            options = OptionsFor(canSave),
        };
    }

    public static string ToolKind(string toolName) => CanonicalName(toolName) switch
    {
        "shell" => "execute",
        "webfetch" => "fetch",
        "edit" or "patch" or "write" => "edit",
        "grep" or "glob" or "context" => "search",
        "read" => "read",
        "subagent" => "think",
        _ => "other",
    };

    /// <summary>解析客户端返回的 session/request_permission 响应。</summary>
    public static AcpPermissionResult ParseResult(JsonElement response)
    {
        var outcome = AcpJson.Prop(response, "outcome");
        var kind = AcpJson.S(outcome, "outcome");
        var optionId = AcpJson.S(outcome, "optionId");
        return new AcpPermissionResult(kind ?? "cancelled", optionId);
    }

    /// <summary>
    /// 端到端询问：先经 PermissionService 判定，只有 Ask 才向 ACP 客户端发请求；
    /// "always" 会写回 PermissionService.RememberAlways。
    /// </summary>
    public static async Task<PermissionDecision> AskAsync(
        IAcpPeer peer,
        string clientSessionId,
        PermissionService service,
        PermissionRequest request,
        AgentKind kind,
        string toolCallId,
        IReadOnlyDictionary<string, object?>? input = null,
        string? message = null,
        IReadOnlyList<string>? resources = null,
        string cwd = ".",
        bool canSave = true,
        CancellationToken ct = default)
    {
        var initial = service.Decide(request.ToolName, request.Fingerprint, request.IsReadOnly, kind);
        if (initial == PermissionBehavior.Allow) return PermissionDecision.Allow;
        if (initial == PermissionBehavior.Deny) return PermissionDecision.Deny;

        var payload = BuildRequest(clientSessionId, toolCallId, request.ToolName, input,
            message, resources, cwd, canSave);
        var response = await peer.RequestAsync(AcpMethods.RequestPermission,
            JsonSerializer.SerializeToElement(payload, AcpJson.Opts), ct);
        var result = ParseResult(response);
        if (result.Persists)
        {
            service.RememberAlways(request.ToolName, request.Fingerprint);
            return PermissionDecision.AlwaysAllow;
        }
        return result.Allows ? PermissionDecision.Allow : PermissionDecision.Deny;
    }
}
