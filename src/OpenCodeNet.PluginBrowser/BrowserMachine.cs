namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of the permission-sync portion of packages/plugin-browser/src/machine.ts:
/// the browser allow rules an attachment grants, reconciliation and rule selection.
/// </summary>
public static class BrowserMachine
{
    public const int PermissionSyncTimeoutMs = 10_000;
    public const int RequestTimeoutMs = 60_000;

    public sealed record PermissionRule(string Action, string Resource, string Effect);

    public static readonly IReadOnlyList<(string Action, string Resource)> Access =
    [
        ("browser", "*"),
        ("skill", BrowserSkill.Id),
    ];

    /// <summary>
    /// A grant that holds only the browser allow, as some versions wrote it, is recognized too so a
    /// revoke or the startup sweep removes it.
    /// </summary>
    public static bool IsGrant(PermissionRule rule) =>
        rule.Effect == "allow" && Access.Any(a => a.Action == rule.Action && a.Resource == rule.Resource);

    /// <summary>
    /// The session's permissions with exactly one set of browser allows or none, every other rule kept in order.
    /// Null when they already are, so a replace writes nothing.
    /// </summary>
    public static IReadOnlyList<PermissionRule>? ReconcileBrowserPermissions(
        IReadOnlyList<PermissionRule>? current,
        bool allow)
    {
        var rules = current ?? Array.Empty<PermissionRule>();
        var kept = rules.Where(r => !IsGrant(r)).ToList();
        var next = allow
            ? kept.Concat(Access.Select(a => new PermissionRule(a.Action, a.Resource, "allow"))).ToList()
            : kept;
        var unchanged = next.Count == rules.Count &&
            next.Select((rule, index) =>
                rule.Action == rules[index].Action &&
                rule.Resource == rules[index].Resource &&
                rule.Effect == rules[index].Effect).All(equal => equal);
        return unchanged ? null : next;
    }

    /// <summary>
    /// The rule that decides `browser` on `operation`, picked as core's Permission.evaluate picks it:
    /// the last rule whose action and resource patterns both match. Null when none matches.
    /// </summary>
    public static PermissionRule? SelectBrowserRule(
        IReadOnlyList<PermissionRule> rules,
        string operation,
        bool ignoreCase = false)
    {
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            var rule = rules[i];
            if (Wildcard.Match("browser", rule.Action, ignoreCase) &&
                Wildcard.Match(operation, rule.Resource, ignoreCase))
                return rule;
        }
        return null;
    }
}
