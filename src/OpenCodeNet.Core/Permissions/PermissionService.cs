using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Permissions;

public enum PermissionBehavior
{
    Allow,
    Ask,
    Deny,
}

public sealed record PermissionRule(string Pattern, PermissionBehavior Behavior);

public sealed record PermissionRequest(string ToolName, string Fingerprint, bool IsReadOnly);

public enum PermissionDecision
{
    Allow,
    AlwaysAllow,
    Deny,
}

/// <summary>
/// 权限决策：Plan 模式只读 → 会话级"总是允许" → 按配置规则匹配 → 默认（只读放行，其余询问）。
/// 配置示例见 opencode-net.json 的 "permission" 字段。
/// </summary>
public sealed class PermissionService
{
    private readonly Dictionary<string, List<PermissionRule>> _rules;
    private readonly IReadOnlyList<SavedPermissionRule> _savedRules;
    private readonly HashSet<string> _alwaysAllowed = new(StringComparer.Ordinal);

    public PermissionService(
        Dictionary<string, List<PermissionRule>>? rules = null,
        IReadOnlyList<SavedPermissionRule>? savedRules = null)
    {
        _rules = rules is null
            ? new Dictionary<string, List<PermissionRule>>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, List<PermissionRule>>(rules, StringComparer.OrdinalIgnoreCase);
        _savedRules = savedRules ?? [];
    }

    /// <summary>解析 opencode-net.json 的 permission 字段：
    /// "read": "allow" 或 "bash": { "git *": "allow", "*": "ask" }。规则按 JSON 中出现的顺序匹配，先匹配先生效。</summary>
    public static PermissionService FromConfig(
        JsonElement? permission,
        IReadOnlyList<SavedPermissionRule>? savedRules = null)
    {
        var rules = new Dictionary<string, List<PermissionRule>>(StringComparer.OrdinalIgnoreCase);
        if (permission is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                var list = new List<PermissionRule>();
                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        if (TryParse(prop.Value.GetString(), out var single))
                            list.Add(new PermissionRule("*", single));
                        break;
                    case JsonValueKind.Object:
                        foreach (var rule in prop.Value.EnumerateObject())
                        {
                            if (rule.Value.ValueKind == JsonValueKind.String && TryParse(rule.Value.GetString(), out var b))
                                list.Add(new PermissionRule(rule.Name, b));
                        }
                        break;
                }
                rules[prop.Name] = list;
            }
        }
        return new PermissionService(rules, savedRules);
    }

    public static bool TryParse(string? value, out PermissionBehavior behavior)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "allow": behavior = PermissionBehavior.Allow; return true;
            case "ask": behavior = PermissionBehavior.Ask; return true;
            case "deny": behavior = PermissionBehavior.Deny; return true;
            default: behavior = PermissionBehavior.Ask; return false;
        }
    }

    public PermissionBehavior Decide(string toolName, string fingerprint, bool isReadOnly, AgentKind kind)
    {
        // 1) 硬规则：Plan 模式只读，非只读工具直接拒绝（即使规则说 allow，即使模型绕过也只读工具可用）
        if (kind == AgentKind.Plan && !isReadOnly) return PermissionBehavior.Deny;

        // 2) 本次会话已选"总是允许"
        if (_alwaysAllowed.Contains(Key(toolName, fingerprint))) return PermissionBehavior.Allow;

        // 3) 持久化规则（后添加者优先匹配）
        for (var i = _savedRules.Count - 1; i >= 0; i--)
        {
            var saved = _savedRules[i];
            if (string.Equals(saved.Tool, toolName, StringComparison.OrdinalIgnoreCase) &&
                Wildcard.IsMatch(saved.Pattern, fingerprint))
                return saved.Behavior;
        }

        // 4) 配置规则
        if (_rules.TryGetValue(toolName, out var list))
        {
            foreach (var rule in list)
                if (Wildcard.IsMatch(rule.Pattern, fingerprint)) return rule.Behavior;
        }

        // 5) 默认：只读放行，其余都问
        return isReadOnly ? PermissionBehavior.Allow : PermissionBehavior.Ask;
    }

    public void RememberAlways(string toolName, string fingerprint) => _alwaysAllowed.Add(Key(toolName, fingerprint));

    private static string Key(string tool, string fingerprint) => tool.ToLowerInvariant() + "\0" + fingerprint;
}
