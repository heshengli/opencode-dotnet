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
public sealed record SessionSearchHit(string Id, string Title, DateTimeOffset UpdatedAt, int? MessageIndex, string? Snippet);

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

    /// <summary>对齐 origin/dev：会话搜索默认匹配所有关键词（all words），标题与消息正文均可命中。</summary>
    public IReadOnlyList<SessionSearchHit> Search(string query, int limit = 20)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        if (!Directory.Exists(_dir)) return [];
        var hits = new List<SessionSearchHit>();
        foreach (var file in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(file), JsonOpts);
                if (s is null) continue;
                var title = s.Title ?? "";
                var body = string.Join("\n", s.Messages.Select(m => m.Content ?? ""));
                var hay = title + "\n" + body;
                if (words.All(w => hay.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    var matchedMessage = s.Messages.Select((m, idx) => (m, idx))
                        .FirstOrDefault(x => words.All(w => (x.m.Content ?? "").Contains(w, StringComparison.OrdinalIgnoreCase)));
                    var preview = matchedMessage.m?.Content
                        ?? s.Messages.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Content))?.Content;
                    hits.Add(new SessionSearchHit(s.Id, title, s.UpdatedAt,
                        matchedMessage.m is null ? null : matchedMessage.idx,
                        preview is { Length: > 0 } c ? c[..Math.Min(c.Length, 200)] : null));
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        return hits.OrderByDescending(h => h.UpdatedAt).Take(limit).ToList();
    }

    /// <summary>对齐 origin/dev session fork：从指定消息处复制出新会话分支。</summary>
    public async Task<Session?> ForkAsync(string id, int? upToMessageIndex = null, CancellationToken cancellationToken = default)
    {
        var src = await LoadAsync(id, cancellationToken);
        if (src is null) return null;
        var cut = upToMessageIndex is null ? src.Messages.Count : Math.Clamp(upToMessageIndex.Value, 0, src.Messages.Count);
        var fork = Session.New(src.AgentKind, src.Model);
        fork.Title = string.IsNullOrWhiteSpace(src.Title) ? "" : src.Title + " (fork)";
        fork.Messages = src.Messages.Take(cut).Select(m => new ChatMessage
        {
            Role = m.Role,
            Content = m.Content,
            ToolCalls = m.ToolCalls is null ? null : [.. m.ToolCalls],
            ToolCallId = m.ToolCallId,
            ToolName = m.ToolName,
        }).ToList();
        await SaveAsync(fork, cancellationToken);
        return fork;
    }

    /// <summary>对齐 origin/dev session revert：回退到指定消息之前，并保存快照以便恢复。</summary>
    public async Task<Session?> RevertAsync(string id, int toMessageIndex, CancellationToken cancellationToken = default)
    {
        var s = await LoadAsync(id, cancellationToken);
        if (s is null) return null;
        var cut = Math.Clamp(toMessageIndex, 0, s.Messages.Count);
        var snapshotDir = Path.Combine(_dir, "snapshots");
        Directory.CreateDirectory(snapshotDir);
        var snapPath = Path.Combine(snapshotDir, $"{s.Id}-{DateTime.UtcNow:yyyyMMddHHmmssfff}.json");
        await File.WriteAllTextAsync(snapPath, JsonSerializer.Serialize(s, JsonOpts), cancellationToken);

        s.Messages = s.Messages.Take(cut).ToList();
        await SaveAsync(s, cancellationToken);
        return s;
    }

    public async Task<bool> RenameAsync(string id, string title, CancellationToken cancellationToken = default)
    {
        var s = await LoadAsync(id, cancellationToken);
        if (s is null) return false;
        s.Title = title.Trim();
        await SaveAsync(s, cancellationToken);
        return true;
    }

    public async Task<bool> EditMessageAsync(string id, int index, string content, CancellationToken cancellationToken = default)
    {
        var s = await LoadAsync(id, cancellationToken);
        if (s is null || index < 0 || index >= s.Messages.Count) return false;
        s.Messages[index].Content = content;
        await SaveAsync(s, cancellationToken);
        return true;
    }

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
