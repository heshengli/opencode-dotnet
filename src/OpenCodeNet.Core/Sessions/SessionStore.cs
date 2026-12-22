using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;

namespace OpenCodeNet.Core.Sessions;

public sealed class Session
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public AgentKind AgentKind { get; set; } = AgentKind.Build;
    public string? Model { get; set; }
    public List<ChatMessage> Messages { get; set; } = [];

    public static Session New(AgentKind kind, string? model) => new()
    {
        Id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4],
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        AgentKind = kind,
        Model = model,
    };
}

public sealed record SessionSummary(string Id, string Title, DateTimeOffset UpdatedAt, int MessageCount, AgentKind AgentKind);

/// <summary>会话存储：工作区下 .opencode-net/sessions/{id}.json，原子写入（先写 .tmp 再 Move）。</summary>
public sealed class SessionStore
{
    private readonly string _dir;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SessionStore(string workspaceRoot)
    {
        _dir = Path.Combine(workspaceRoot, ".opencode-net", "sessions");
    }

    public string DirectoryPath => _dir;

    public async Task SaveAsync(Session session, CancellationToken cancellationToken = default)
    {
        session.UpdatedAt = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, session.Id + ".json");
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(session, JsonOpts), cancellationToken);
        File.Move(tmp, path, overwrite: true);
    }

    public async Task<Session?> LoadAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!IsSafeId(id)) return null;
        var path = Path.Combine(_dir, id + ".json");
        if (!File.Exists(path)) return null;
        var json = await File.ReadAllTextAsync(path, cancellationToken);
        return JsonSerializer.Deserialize<Session>(json, JsonOpts);
    }

    public IReadOnlyList<SessionSummary> List()
    {
        if (!Directory.Exists(_dir)) return [];
        var list = new List<SessionSummary>();
        foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(file), JsonOpts);
                if (s is null) continue;
                list.Add(new SessionSummary(s.Id, s.Title, s.UpdatedAt, s.Messages.Count, s.AgentKind));
            }
            catch (Exception ex) when (ex is JsonException or IOException) { /* 跳过损坏的会话文件 */ }
        }
        return list.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public async Task<Session?> FindLatestAsync(CancellationToken cancellationToken = default)
    {
        var latest = List().FirstOrDefault();
        return latest is null ? null : await LoadAsync(latest.Id, cancellationToken);
    }

    public bool Delete(string id)
    {
        if (!IsSafeId(id)) return false;
        var path = Path.Combine(_dir, id + ".json");
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public string GetPath(string id) => IsSafeId(id) ? Path.Combine(_dir, id + ".json") : "";

    public async Task<string> ExportAsync(string id, CancellationToken cancellationToken = default)
    {
        var session = await LoadAsync(id, cancellationToken)
            ?? throw new FileNotFoundException($"找不到会话: {id}");
        return JsonSerializer.Serialize(session, JsonOpts);
    }

    public async Task<Session?> ImportAsync(string json, CancellationToken cancellationToken = default)
    {
        var session = JsonSerializer.Deserialize<Session>(json, JsonOpts)
            ?? throw new JsonException("会话 JSON 无效");
        if (!IsSafeId(session.Id)) throw new JsonException("会话 ID 不安全");
        await SaveAsync(session, cancellationToken);
        return session;
    }

    private static bool IsSafeId(string id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
}
