using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeNet.Core.Permissions;

public sealed record SavedPermissionRule(
    string Id,
    string Tool,
    string Pattern,
    PermissionBehavior Behavior,
    string? Note = null,
    DateTimeOffset CreatedAt = default);

/// <summary>
/// 持久化权限规则：workspace/.opencode-net/permission-rules.json。
/// 对应 OpenCode permission.saved.list/update/remove 的教学版。
/// </summary>
public sealed class PermissionRuleStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public PermissionRuleStore(string workspaceRoot)
    {
        DirectoryPath = Path.Combine(workspaceRoot, ".opencode-net");
        FilePath = Path.Combine(DirectoryPath, "permission-rules.json");
    }

    public string DirectoryPath { get; }
    public string FilePath { get; }

    public IReadOnlyList<SavedPermissionRule> List()
    {
        if (!File.Exists(FilePath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<SavedPermissionRule>>(File.ReadAllText(FilePath), JsonOpts) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    public SavedPermissionRule Add(string tool, string pattern, PermissionBehavior behavior, string? note = null)
    {
        var rule = new SavedPermissionRule(
            Guid.NewGuid().ToString("N")[..8],
            tool.Trim(),
            pattern.Trim(),
            behavior,
            string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            DateTimeOffset.UtcNow);
        var rules = List().ToList();
        rules.Add(rule);
        Save(rules);
        return rule;
    }

    public bool Remove(string id)
    {
        var rules = List().ToList();
        var removed = rules.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) Save(rules);
        return removed;
    }

    public void Clear()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }

    private void Save(IReadOnlyList<SavedPermissionRule> rules)
    {
        Directory.CreateDirectory(DirectoryPath);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rules, JsonOpts));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
