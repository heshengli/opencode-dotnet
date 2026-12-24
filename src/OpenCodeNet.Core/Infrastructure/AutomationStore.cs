using System.Text.Json;

namespace OpenCodeNet.Core.Infrastructure;

/// <summary>对齐 origin/dev packages/core/src/automation：自动化任务定义（定时/事件触发）。</summary>
public sealed record Automation(
    string Id,
    string Name,
    string Prompt,
    string Trigger,          // "cron" | "event" | "manual"
    string? Schedule = null, // cron 表达式或事件名
    bool Enabled = true,
    DateTimeOffset? LastRun = null);

public sealed class AutomationStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public AutomationStore(string workspaceRoot)
    {
        var dir = Path.Combine(workspaceRoot, ".opencode-net");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "automations.json");
    }

    public IReadOnlyList<Automation> List()
    {
        if (!File.Exists(_path)) return [];
        try { return JsonSerializer.Deserialize<List<Automation>>(File.ReadAllText(_path), JsonOpts) ?? []; }
        catch (JsonException) { return []; }
    }

    public void Save(IEnumerable<Automation> items)
    {
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items.ToList(), JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }

    public Automation Add(string name, string prompt, string trigger, string? schedule = null)
    {
        var item = new Automation(
            Guid.NewGuid().ToString("N")[..8], name, prompt, trigger, schedule, true);
        var list = List().ToList();
        list.Add(item);
        Save(list);
        return item;
    }

    public bool Remove(string id)
    {
        var list = List().ToList();
        var removed = list.RemoveAll(a => a.Id == id) > 0;
        if (removed) Save(list);
        return removed;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        var list = List().ToList();
        var idx = list.FindIndex(a => a.Id == id);
        if (idx < 0) return false;
        list[idx] = list[idx] with { Enabled = enabled };
        Save(list);
        return true;
    }

    public bool MarkRun(string id)
    {
        var list = List().ToList();
        var idx = list.FindIndex(a => a.Id == id);
        if (idx < 0) return false;
        list[idx] = list[idx] with { LastRun = DateTimeOffset.UtcNow };
        Save(list);
        return true;
    }
}
