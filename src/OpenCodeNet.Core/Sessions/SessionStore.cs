using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Sessions;

public sealed class Session
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public AgentKind AgentKind { get; set; } = AgentKind.Build;
    public string? Model { get; set; }
    /// <summary>父会话 ID（对齐 origin/dev Session.parentID，用于 subagent / cross-session 深度限制）。</summary>
    public string? ParentId { get; set; }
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

/// <summary>
/// 会话存储：默认后端为 Drizzle 兼容的结构化 SQLite（session_v2 + session_message），
/// 首次打开时自动把旧 .opencode-net/sessions/*.json 迁移入库；revert 快照仍以 JSON 保留便于人工恢复。
/// </summary>
public sealed class SessionStore : IDisposable
{
    private readonly string _workspaceRoot;
    private readonly string _dir;
    private readonly StructuredDatabase _db;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SessionStore(string workspaceRoot)
    {
        _workspaceRoot = workspaceRoot;
        _dir = Path.Combine(workspaceRoot, ".opencode-net", "sessions");
        _db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(workspaceRoot));
        var root = Path.GetFullPath(workspaceRoot);
        var projectId = "local:" + root;
        _db.UpsertProject(projectId, root, Path.GetFileName(root));
        _db.AddProjectDirectory(projectId, root);
        MigrateLegacyFilesOnce();
    }

    /// <summary>供需要访问底层结构化数据库的组件使用。</summary>
    public StructuredDatabase Database => _db;

    public string DirectoryPath => _dir;
    public string WorkspaceRoot => _workspaceRoot;

    private void MigrateLegacyFilesOnce()
    {
        if (!Directory.Exists(_dir)) return;
        if (_db.GetKv("session_store_migrated") == "1") return;
        _db.ImportFromWorkspace(_workspaceRoot);
        _db.SetKv("session_store_migrated", "1");
    }

    public Task SaveAsync(Session session, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        session.UpdatedAt = DateTimeOffset.UtcNow;
        var root = Path.GetFullPath(_workspaceRoot);
        var projectId = "local:" + root;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _db.UpsertSession(new SessionRecord(
            session.Id, projectId, null, session.ParentId, null, null, session.Id, root, null,
            session.Title, "v2", null, 0, 0, 0, 0, 0, 0, null, null,
            session.AgentKind.ToString().ToLowerInvariant(), session.Model,
            session.CreatedAt.ToUnixTimeMilliseconds(), now,
            null, null, null, null, null, null, 0, false));
        _db.DeleteMessages(session.Id);
        for (var i = 0; i < session.Messages.Count; i++)
            _db.InsertMessage($"{session.Id}:{i}", session.Id, session.Messages[i].Role.ToString(), i,
                JsonSerializer.Serialize(session.Messages[i], JsonOpts));
        return Task.CompletedTask;
    }

    public Task<Session?> LoadAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSafeId(id)) return Task.FromResult<Session?>(null);
        var rec = _db.GetSession(id);
        if (rec is null) return Task.FromResult<Session?>(null);
        var session = FromRecord(rec);
        foreach (var msg in _db.ListMessages(id))
        {
            try
            {
                var chat = JsonSerializer.Deserialize<ChatMessage>(msg.Data, JsonOpts);
                if (chat is not null) session.Messages.Add(chat);
            }
            catch (JsonException) { /* 跳过损坏消息 */ }
        }
        return Task.FromResult<Session?>(session);
    }

    public IReadOnlyList<SessionSummary> List()
    {
        var list = new List<SessionSummary>();
        foreach (var rec in _db.ListSessions())
        {
            if (!IsSafeId(rec.Id)) continue;
            list.Add(new SessionSummary(rec.Id, rec.Title ?? "", FromUnix(rec.TimeUpdated),
                (int)_db.MessageCount(rec.Id), ParseAgent(rec.Agent)));
        }
        return list.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public async Task<Session?> FindLatestAsync(CancellationToken cancellationToken = default)
    {
        var latest = List().FirstOrDefault();
        return latest is null ? null : await LoadAsync(latest.Id, cancellationToken);
    }

    public bool Delete(string id) => IsSafeId(id) && _db.DeleteSession(id);

    public string GetPath(string id) => IsSafeId(id) ? Path.Combine(_dir, id + ".json") : "";

    /// <summary>对齐 origin/dev：会话搜索默认匹配所有关键词（all words），标题与消息正文均可命中。</summary>
    public IReadOnlyList<SessionSearchHit> Search(string query, int limit = 20)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        var hits = new List<SessionSearchHit>();
        foreach (var rec in _db.ListSessions())
        {
            if (!IsSafeId(rec.Id)) continue;
            var messages = LoadMessages(rec.Id);
            var title = rec.Title ?? "";
            var body = string.Join("\n", messages.Select(m => m.Content ?? ""));
            var hay = title + "\n" + body;
            if (!words.All(w => hay.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            var matched = messages.Select((m, idx) => (m, idx))
                .FirstOrDefault(x => words.All(w => (x.m.Content ?? "").Contains(w, StringComparison.OrdinalIgnoreCase)));
            var preview = matched.m?.Content
                ?? messages.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Content))?.Content;
            hits.Add(new SessionSearchHit(rec.Id, title, FromUnix(rec.TimeUpdated),
                matched.m is null ? null : matched.idx,
                preview is { Length: > 0 } c ? c[..Math.Min(c.Length, 200)] : null));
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

    public async Task<string> ExportAsync(string id, CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await LoadAsync(id, cancellationToken)
            ?? throw new FileNotFoundException($"找不到会话: {id}"), JsonOpts);

    public async Task<Session?> ImportAsync(string json, CancellationToken cancellationToken = default)
    {
        var session = JsonSerializer.Deserialize<Session>(json, JsonOpts)
            ?? throw new JsonException("会话 JSON 无效");
        if (!IsSafeId(session.Id)) throw new JsonException("会话 ID 不安全");
        await SaveAsync(session, cancellationToken);
        return session;
    }

    private List<ChatMessage> LoadMessages(string id)
    {
        var list = new List<ChatMessage>();
        foreach (var msg in _db.ListMessages(id))
        {
            try
            {
                var chat = JsonSerializer.Deserialize<ChatMessage>(msg.Data, JsonOpts);
                if (chat is not null) list.Add(chat);
            }
            catch (JsonException) { /* 跳过损坏消息 */ }
        }
        return list;
    }

    private static Session FromRecord(SessionRecord rec) => new()
    {
        Id = rec.Id,
        Title = rec.Title ?? "",
        CreatedAt = FromUnix(rec.TimeCreated),
        UpdatedAt = FromUnix(rec.TimeUpdated),
        AgentKind = ParseAgent(rec.Agent),
        Model = rec.Model,
        ParentId = rec.ParentId,
    };

    private static DateTimeOffset FromUnix(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static AgentKind ParseAgent(string? agent) =>
        string.Equals(agent, "plan", StringComparison.OrdinalIgnoreCase) ? AgentKind.Plan : AgentKind.Build;

    public void Dispose() => _db.Dispose();

    private static bool IsSafeId(string id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
}
