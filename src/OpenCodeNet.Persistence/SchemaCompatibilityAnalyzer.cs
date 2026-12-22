namespace OpenCodeNet.Persistence;

public enum SchemaIssueSeverity
{
    Info,
    Warning,
    Breaking,
}

public sealed record SchemaCompatibilityIssue(
    SchemaIssueSeverity Severity,
    string Code,
    string Message);

public sealed record SchemaCompatibilityReport(
    bool IsCompatible,
    IReadOnlyList<SchemaCompatibilityIssue> Issues)
{
    public static SchemaCompatibilityReport From(IEnumerable<SchemaCompatibilityIssue> issues)
    {
        var list = issues.ToList();
        return new SchemaCompatibilityReport(!list.Any(i => i.Severity == SchemaIssueSeverity.Breaking), list);
    }
}

/// <summary>
/// 对比两个 schema 版本，检测破坏性变更。
/// 规则面向 append-only 事件：历史事件必须仍能被当前 schema 正确解释。
/// </summary>
public static class SchemaCompatibilityAnalyzer
{
    public static SchemaCompatibilityReport Compare(EventSchemaInput baseline, EventSchemaInput candidate)
    {
        var issues = new List<SchemaCompatibilityIssue>();
        var baseEvents = baseline.Events.ToDictionary(e => (e.Type, e.Version));
        var candidateEvents = candidate.Events.ToDictionary(e => (e.Type, e.Version));

        foreach (var key in baseEvents.Keys.Except(candidateEvents.Keys))
            issues.Add(new SchemaCompatibilityIssue(
                SchemaIssueSeverity.Breaking,
                "EVENT_REMOVED",
                $"事件 {key.Type} v{key.Version} 被移除"));

        foreach (var key in candidateEvents.Keys.Except(baseEvents.Keys))
            issues.Add(new SchemaCompatibilityIssue(
                SchemaIssueSeverity.Info,
                "EVENT_ADDED",
                $"新增事件 {key.Type} v{key.Version}"));

        foreach (var key in baseEvents.Keys.Intersect(candidateEvents.Keys))
        {
            var old = baseEvents[key];
            var next = candidateEvents[key];

            foreach (var field in old.RequiredFields.Except(next.RequiredFields))
                issues.Add(new SchemaCompatibilityIssue(
                    SchemaIssueSeverity.Breaking,
                    "REQUIRED_FIELD_REMOVED",
                    $"{key.Type} v{key.Version}: 必填字段 {field} 被移除"));

            foreach (var field in next.RequiredFields.Except(old.RequiredFields))
                issues.Add(new SchemaCompatibilityIssue(
                    SchemaIssueSeverity.Breaking,
                    "REQUIRED_FIELD_ADDED",
                    $"{key.Type} v{key.Version}: 新增必填字段 {field}"));

            var oldFields = (old.Fields ?? []).ToDictionary(f => f.Name);
            var newFields = (next.Fields ?? []).ToDictionary(f => f.Name);

            foreach (var name in oldFields.Keys.Except(newFields.Keys))
                issues.Add(new SchemaCompatibilityIssue(
                    SchemaIssueSeverity.Breaking,
                    "FIELD_REMOVED",
                    $"{key.Type} v{key.Version}: 字段 {name} 被移除"));

            foreach (var name in newFields.Keys.Except(oldFields.Keys))
                issues.Add(new SchemaCompatibilityIssue(
                    SchemaIssueSeverity.Info,
                    "FIELD_ADDED",
                    $"{key.Type} v{key.Version}: 新增字段 {name}"));

            foreach (var name in oldFields.Keys.Intersect(newFields.Keys))
            {
                if (!string.Equals(oldFields[name].Type, newFields[name].Type, StringComparison.OrdinalIgnoreCase))
                    issues.Add(new SchemaCompatibilityIssue(
                        SchemaIssueSeverity.Breaking,
                        "FIELD_TYPE_CHANGED",
                        $"{key.Type} v{key.Version}: 字段 {name} 类型从 {oldFields[name].Type} 改为 {newFields[name].Type}"));

                if (!oldFields[name].Required && newFields[name].Required)
                    issues.Add(new SchemaCompatibilityIssue(
                        SchemaIssueSeverity.Breaking,
                        "OPTIONAL_TO_REQUIRED",
                        $"{key.Type} v{key.Version}: 字段 {name} 从可选改为必填"));
            }

            if (old.UpcastToVersion != next.UpcastToVersion)
                issues.Add(new SchemaCompatibilityIssue(
                    SchemaIssueSeverity.Warning,
                    "UPCAST_TARGET_CHANGED",
                    $"{key.Type} v{key.Version}: upcast 目标从 {old.UpcastToVersion?.ToString() ?? "none"} 改为 {next.UpcastToVersion?.ToString() ?? "none"}"));
        }

        return SchemaCompatibilityReport.From(issues);
    }
}
