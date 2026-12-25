using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Config;

/// <summary>对齐 specs/v2/provider-policy.md：策略语句的 effect/action/resource。</summary>
public sealed record PolicyStatement(string Effect, string Action, string Resource);

/// <summary>策略决策，默认 allow（无策略时保持默认体验）。</summary>
public sealed record PolicyDecision(bool Allowed, string? MatchedStatement = null);

/// <summary>
/// Provider Policy 引擎（对齐 origin/dev specs/v2/provider-policy.md）：
/// 匹配语句按顺序应用，最后一条匹配生效；action/resource 支持通配符。
/// </summary>
public sealed class ProviderPolicy
{
    private readonly IReadOnlyList<PolicyStatement> _statements;

    public ProviderPolicy(IEnumerable<PolicyStatement> statements) => _statements = statements.ToList();

    /// <summary>从配置 experimental.policies 节点加载。</summary>
    public static ProviderPolicy Load(string workspaceRoot)
    {
        var path = Path.Combine(workspaceRoot, ConfigLoader.FileName);
        return LoadFromJson(File.Exists(path) ? File.ReadAllText(path) : "{}");
    }

    public static ProviderPolicy LoadFromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("experimental", out var exp) ||
                exp.ValueKind != JsonValueKind.Object ||
                !exp.TryGetProperty("policies", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return new ProviderPolicy([]);
            var validActions = new HashSet<string>(StringComparer.Ordinal)
            {
                "provider.use", "tool.use", "integration.connect", "integration.use",
                "mcp.use", "skill.use", "plugin.use", "websearch.use",
            };
            var list = new List<PolicyStatement>();
            foreach (var item in arr.EnumerateArray())
            {
                var effect = Get(item, "effect");
                var action = Get(item, "action");
                var resource = Get(item, "resource");
                if (effect is not ("allow" or "deny") || !validActions.Contains(action) || string.IsNullOrEmpty(resource))
                    continue;
                list.Add(new PolicyStatement(effect, action, resource));
            }
            return new ProviderPolicy(list);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new ProviderPolicy([]);
        }
    }

    public PolicyDecision Evaluate(string action, string resource)
    {
        PolicyDecision decision = new(true);
        foreach (var s in _statements)
        {
            if (WildcardMatch(s.Action, action) && WildcardMatch(s.Resource, resource))
                decision = new PolicyDecision(s.Effect == "allow", $"{s.Effect} {s.Action} {s.Resource}");
        }
        return decision;
    }

    public bool IsProviderAllowed(string providerId) => Evaluate("provider.use", providerId).Allowed;
    public bool IsMcpAllowed(string serverName) => Evaluate("mcp.use", serverName).Allowed;
    public bool IsSkillAllowed(string skillId) => Evaluate("skill.use", skillId).Allowed;

    private static string Get(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    /// <summary>对齐 opencode 通配符匹配：* 匹配任意字符序列，大小写不敏感。</summary>
    public static bool WildcardMatch(string pattern, string value)
    {
        if (string.IsNullOrEmpty(pattern)) return false;
        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
