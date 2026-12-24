using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OpenCodeNet.Persistence;

public sealed record WorkspaceRecord(string Id, string Provider, string? Binding, long CreatedAt, long LastUsedAt);
public sealed record ProjectRecord(
    string Id, string Worktree, string? Vcs, string? Name, string? IconUrl, string? IconUrlOverride, string? IconColor,
    long TimeCreated, long TimeUpdated, long? TimeInitialized, long TimeActive, long? TimeArchived,
    string Sandboxes, string? Commands);
public sealed record SessionRecord(
    string Id, string ProjectId, string? WorkspaceId, string? ParentId, string? ForkSessionId,
    string? ForkBoundary, string Slug, string Directory, string? Path, string? Title, string Version,
    string? Metadata, double Cost, long TokensInput, long TokensOutput, long TokensReasoning,
    long TokensCacheRead, long TokensCacheWrite, string? Revert, string? Permission, string? Agent,
    string? Model, long TimeCreated, long TimeUpdated, long? TimeBusy, long? TimeIdle,
    long? TimeViewed, string? IdleOutcome, long? TimeArchived, long? TimeSuspended,
    int ResumeAttempts, bool Doorbell);
public sealed record MessageRecord(string Id, string SessionId, string Type, long Seq, long TimeCreated, long TimeUpdated, string Data);
public sealed record PartRecord(string MessageId, string SessionId, int Ordinal, string Type, string? CallId, long TimeCreated, long TimeUpdated, string Data);
public sealed record InboxRecord(string Id, string SessionId, string Type, string Payload, string Delivery, bool WakeOnRestart, long EnqueuedSeq, long TimeCreated);
public sealed record EventRow(long Seq, string AggregateId, string Type, string Data, long Created);
public sealed record InstructionStateRow(string SessionId, long EpochStart, long ThroughSeq, string InitialValues, string CurrentValues);
public sealed record InstructionEntryRow(string SessionId, string Key, string? Value, bool Removed, long TimeCreated, long TimeUpdated);
public sealed record PermissionRow(string Id, string ProjectId, string Action, string Resource, long TimeCreated, long TimeUpdated);
public sealed record JobRecord(
    string NotificationId, string Id, string SessionId, string? ChildSessionId, string Kind,
    string? Title, string Status, string? Output, string? Error, string Recovery,
    long TimeCreated, long TimeUpdated);

/// <summary>
/// 结构化 SQLite 数据库访问层（对齐 OpenCode Drizzle schema.gen.ts 的 33 表）：
/// 按 session / message / part / inbox / event / instruction / permission 等聚合提供 typed 读写，
/// 并支持把现有 .opencode-net JSON 文件数据导入结构化表。
/// </summary>
public sealed class StructuredDatabase : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions FileOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    private readonly SqliteConnection _conn;
    private readonly string _workspaceRoot;
    private SqliteTransaction? _tx;

    private StructuredDatabase(SqliteConnection conn, string workspaceRoot)
    {
        _conn = conn;
        _workspaceRoot = workspaceRoot;
    }

    /// <summary>结构化数据库所属的工作区根目录。</summary>
    public string WorkspaceRoot => _workspaceRoot;

    /// <summary>在单个 SQLite 事务内执行动作；嵌套调用沿用外层事务。</summary>
    public T InTransaction<T>(Func<T> action)
    {
        if (_tx is not null) return action();
        using var tx = _conn.BeginTransaction();
        _tx = tx;
        try
        {
            var result = action();
            tx.Commit();
            _tx = null;
            return result;
        }
        catch
        {
            tx.Rollback();
            _tx = null;
            throw;
        }
    }

    public static StructuredDatabase Open(string databasePath, IEnumerable<DatabaseMigration>? extra = null,
        string? workspaceRoot = null)
    {
        var status = DatabaseMigrationRunner.Apply(databasePath, extra);
        var conn = new SqliteConnection(DatabaseMigrationRunner.ConnectionString(databasePath));
        conn.Open();
        // WAL + busy_timeout：允许多个运行时组件共享同一数据库文件时的并发读写
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
            cmd.ExecuteNonQuery();
        }
        var full = Path.GetFullPath(databasePath);
        var root = workspaceRoot ?? Path.GetFullPath(
            Path.GetDirectoryName(Path.GetDirectoryName(full)) ?? Path.GetDirectoryName(full) ?? ".");
        return new StructuredDatabase(conn, root);
    }

    /// <summary>默认数据库路径（工作区下 .opencode-net/opencode.db）。</summary>
    public static string DefaultPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, ".opencode-net", "opencode.db");

    /// <summary>确保全局指令状态的所有者会话存在（instruction_state 外键指向 session_v2）。</summary>
    public void EnsureGlobalInstructionOwner(string workspaceRoot)
    {
        const string owner = "_global_instructions";
        if (Scalar<string?>("SELECT id FROM session_v2 WHERE id=$id", ("$id", owner)) is not null) return;
        var root = Path.GetFullPath(workspaceRoot);
        var projectId = "local:" + root;
        UpsertProject(projectId, root, Path.GetFileName(root));
        AddProjectDirectory(projectId, root);
        var now = Now();
        UpsertSession(new SessionRecord(owner, projectId, null, null, null, null, owner, root,
            null, null, "v2", null, 0, 0, 0, 0, 0, 0, null, null, null, null,
            now, now, null, null, null, null, null, null, 0, false));
    }

    /// <summary>确保会话在 session_v2 中存在（供 inbox / instruction 等外键引用）。</summary>
    public void EnsureSession(string sessionId, string? workspaceRoot = null)
    {
        if (string.IsNullOrEmpty(sessionId) || Scalar<string?>("SELECT id FROM session_v2 WHERE id=$id", ("$id", sessionId)) is not null)
            return;
        var root = Path.GetFullPath(workspaceRoot ?? Directory.GetCurrentDirectory());
        var projectId = "local:" + root;
        UpsertProject(projectId, root, Path.GetFileName(root));
        AddProjectDirectory(projectId, root);
        var now = Now();
        UpsertSession(new SessionRecord(sessionId, projectId, null, null, null, null, sessionId, root,
            null, null, "v2", null, 0, 0, 0, 0, 0, 0, null, null, "build", null,
            now, now, null, null, null, null, null, null, 0, false));
    }

    public long MessageCount(string sessionId) =>
        Scalar<long>("SELECT COUNT(*) FROM session_message WHERE session_id=$sid", ("$sid", sessionId));

    public void DeleteMessages(string sessionId) =>
        Run("DELETE FROM session_message WHERE session_id=$sid", ("$sid", sessionId));

    public DatabaseMigrationStatus Status(IEnumerable<DatabaseMigration>? extra = null) =>
        DatabaseMigrationRunner.Status(_conn.DataSource, extra);

    public IReadOnlyList<string> Tables => QueryAll(
        "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name",
        r => r.GetString(0));

    public IReadOnlyList<string> Indexes => QueryAll(
        "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%' ORDER BY name",
        r => r.GetString(0));

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ---------- KV ----------
    public void SetKv(string key, string value)
    {
        var now = Now();
        Run("""
            INSERT INTO kv (key, value, time_created, time_updated) VALUES ($key, $value, $now, $now)
            ON CONFLICT(key) DO UPDATE SET value=$value, time_updated=$now
            """, ("$key", key), ("$value", value), ("$now", now));
    }

    public string? GetKv(string key) => Scalar<string?>("SELECT value FROM kv WHERE key=$key", ("$key", key));

    // ---------- Workspace / Project ----------
    public void UpsertWorkspace(string id, string provider, string? binding = null)
    {
        var now = Now();
        Run("""
            INSERT INTO workspace (id, provider, binding, created_at, last_used_at)
            VALUES ($id, $provider, $binding, $now, $now)
            ON CONFLICT(id) DO UPDATE SET provider=$provider, binding=$binding, last_used_at=$now
            """, ("$id", id), ("$provider", provider), ("$binding", (object?)binding ?? DBNull.Value), ("$now", now));
    }

    public WorkspaceRecord? GetWorkspace(string id) => QueryOne(
        "SELECT id, provider, binding, created_at, last_used_at FROM workspace WHERE id=$id",
        r => new WorkspaceRecord(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3), r.GetInt64(4)),
        ("$id", id));

    public void UpsertProject(string id, string worktree, string? name = null, string? vcs = null,
        string? iconUrl = null, string? iconColor = null, string sandboxes = "[]", string? commands = null,
        string? iconUrlOverride = null)
    {
        var now = Now();
        Run("""
            INSERT INTO project (id, worktree, vcs, name, icon_url, icon_url_override, icon_color,
                                 time_created, time_updated, time_initialized, time_active, sandboxes, commands)
            VALUES ($id, $worktree, $vcs, $name, $icon_url, $icon_url_override, $icon_color,
                    $now, $now, $now, 0, $sandboxes, $commands)
            ON CONFLICT(id) DO UPDATE SET
              worktree=$worktree, vcs=$vcs, name=$name, icon_url=$icon_url,
              icon_url_override=$icon_url_override, icon_color=$icon_color,
              time_updated=$now, sandboxes=$sandboxes, commands=$commands
            """,
            ("$id", id), ("$worktree", worktree), ("$vcs", (object?)vcs ?? DBNull.Value),
            ("$name", (object?)name ?? DBNull.Value), ("$icon_url", (object?)iconUrl ?? DBNull.Value),
            ("$icon_url_override", (object?)iconUrlOverride ?? DBNull.Value),
            ("$icon_color", (object?)iconColor ?? DBNull.Value), ("$now", now),
            ("$sandboxes", sandboxes), ("$commands", (object?)commands ?? DBNull.Value));
    }

    /// <summary>对齐上游 project/sql.ts upsertProject：仅插入新行，或在 VCS 类型变化时更新 vcs，不改其它字段。</summary>
    public void UpsertProjectDiscovered(string id, string canonical, string? vcs)
    {
        var now = Now();
        Run("""
            INSERT INTO project (id, worktree, vcs, sandboxes, time_created, time_updated, time_initialized, time_active)
            VALUES ($id, $canonical, $vcs, '[]', $now, $now, $now, $now)
            ON CONFLICT(id) DO UPDATE SET vcs=$vcs
              WHERE ($vcs IS NOT NULL AND (project.vcs IS NULL OR project.vcs != $vcs))
                 OR ($vcs IS NULL AND project.vcs IS NOT NULL)
            """, ("$id", id), ("$canonical", canonical), ("$now", now),
            ("$vcs", (object?)vcs ?? DBNull.Value));
    }

    /// <summary>按完整 ProjectRecord 写入（供 ProjectService 保留时间戳/归档状态）。</summary>
    public void UpsertProject(ProjectRecord p) => Run("""
        INSERT INTO project (id, worktree, vcs, name, icon_url, icon_url_override, icon_color,
                             time_created, time_updated, time_initialized, time_active, time_archived, sandboxes, commands)
        VALUES ($id, $worktree, $vcs, $name, $icon_url, $icon_url_override, $icon_color,
                $created, $updated, $initialized, $active, $archived, $sandboxes, $commands)
        ON CONFLICT(id) DO UPDATE SET
          worktree=$worktree, vcs=$vcs, name=$name, icon_url=$icon_url,
          icon_url_override=$icon_url_override, icon_color=$icon_color,
          time_updated=$updated, time_initialized=$initialized, time_active=$active,
          time_archived=$archived, sandboxes=$sandboxes, commands=$commands
        """,
        ("$id", p.Id), ("$worktree", p.Worktree), ("$vcs", (object?)p.Vcs ?? DBNull.Value),
        ("$name", (object?)p.Name ?? DBNull.Value), ("$icon_url", (object?)p.IconUrl ?? DBNull.Value),
        ("$icon_url_override", (object?)p.IconUrlOverride ?? DBNull.Value),
        ("$icon_color", (object?)p.IconColor ?? DBNull.Value),
        ("$created", p.TimeCreated), ("$updated", p.TimeUpdated),
        ("$initialized", (object?)p.TimeInitialized ?? DBNull.Value), ("$active", p.TimeActive),
        ("$archived", (object?)p.TimeArchived ?? DBNull.Value),
        ("$sandboxes", p.Sandboxes), ("$commands", (object?)p.Commands ?? DBNull.Value));

    public void ArchiveProject(string id, long? archived) =>
        Run("UPDATE project SET time_archived=$archived, time_updated=$now WHERE id=$id",
            ("$archived", (object?)archived ?? DBNull.Value), ("$now", Now()), ("$id", id));

    public ProjectRecord? GetProject(string id) => QueryOne(
        """
        SELECT id, worktree, vcs, name, icon_url, icon_url_override, icon_color, time_created, time_updated,
               time_initialized, time_active, time_archived, sandboxes, commands
        FROM project WHERE id=$id
        """, ReadProject, ("$id", id));

    public IReadOnlyList<ProjectRecord> ListProjects(int? take = null) =>
        QueryAll("""
            SELECT id, worktree, vcs, name, icon_url, icon_url_override, icon_color, time_created, time_updated,
                   time_initialized, time_active, time_archived, sandboxes, commands
            FROM project ORDER BY time_active DESC, time_created DESC
            """ + (take is > 0 ? " LIMIT $take" : ""), ReadProject,
            take is > 0 ? [("$take", (object)take.Value)] : []);

    private static ProjectRecord ReadProject(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), N(r, 2), N(r, 3), N(r, 4), N(r, 5), N(r, 6),
        r.GetInt64(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetInt64(9),
        r.GetInt64(10), r.IsDBNull(11) ? null : r.GetInt64(11), r.GetString(12), N(r, 13));

    public void AddProjectDirectory(string projectId, string directory, string? type = null, string? strategy = null) =>
        Run("""
            INSERT OR IGNORE INTO project_directory (project_id, directory, type, strategy, time_created)
            VALUES ($pid, $dir, $type, $strategy, $now)
            """, ("$pid", projectId), ("$dir", directory),
            ("$type", (object?)type ?? DBNull.Value), ("$strategy", (object?)strategy ?? DBNull.Value), ("$now", Now()));

    public IReadOnlyList<string> ListProjectDirectories(string projectId) => QueryAll(
        "SELECT directory FROM project_directory WHERE project_id=$pid ORDER BY directory", r => r.GetString(0),
        ("$pid", projectId));

    public void AddWorktree(string projectId, string directory, string? strategy = null) =>
        Run("""
            INSERT OR IGNORE INTO worktree (project_id, directory, strategy, time_created)
            VALUES ($pid, $dir, $strategy, $now)
            """, ("$pid", projectId), ("$dir", directory),
            ("$strategy", (object?)strategy ?? DBNull.Value), ("$now", Now()));

    public IReadOnlyList<string> ListWorktrees(string projectId) => QueryAll(
        "SELECT directory FROM worktree WHERE project_id=$pid ORDER BY directory", r => r.GetString(0),
        ("$pid", projectId));

    // ---------- Session ----------
    public void UpsertSession(SessionRecord s)
    {
        Run("""
            INSERT INTO session_v2 (
              id, project_id, workspace_id, parent_id, fork_session_id, fork_boundary, slug, directory, path,
              title, version, metadata, cost, tokens_input, tokens_output, tokens_reasoning,
              tokens_cache_read, tokens_cache_write, revert, permission, agent, model,
              time_created, time_updated, time_busy, time_idle, time_viewed, idle_outcome,
              time_archived, time_suspended, resume_attempts, doorbell)
            VALUES (
              $id, $project_id, $workspace_id, $parent_id, $fork_session_id, $fork_boundary, $slug, $directory, $path,
              $title, $version, $metadata, $cost, $tokens_input, $tokens_output, $tokens_reasoning,
              $tokens_cache_read, $tokens_cache_write, $revert, $permission, $agent, $model,
              $time_created, $time_updated, $time_busy, $time_idle, $time_viewed, $idle_outcome,
              $time_archived, $time_suspended, $resume_attempts, $doorbell)
            ON CONFLICT(id) DO UPDATE SET
              title=$title, metadata=$metadata, version=$version, path=$path, cost=$cost,
              tokens_input=$tokens_input, tokens_output=$tokens_output, tokens_reasoning=$tokens_reasoning,
              tokens_cache_read=$tokens_cache_read, tokens_cache_write=$tokens_cache_write,
              revert=$revert, permission=$permission, agent=$agent, model=$model,
              time_updated=$time_updated, time_busy=$time_busy, time_idle=$time_idle,
              time_viewed=$time_viewed, idle_outcome=$idle_outcome, time_archived=$time_archived,
              time_suspended=$time_suspended, resume_attempts=$resume_attempts, doorbell=$doorbell
            """,
            ("$id", s.Id), ("$project_id", s.ProjectId), ("$workspace_id", (object?)s.WorkspaceId ?? DBNull.Value),
            ("$parent_id", (object?)s.ParentId ?? DBNull.Value), ("$fork_session_id", (object?)s.ForkSessionId ?? DBNull.Value),
            ("$fork_boundary", (object?)s.ForkBoundary ?? DBNull.Value), ("$slug", s.Slug), ("$directory", s.Directory),
            ("$path", (object?)s.Path ?? DBNull.Value), ("$title", (object?)s.Title ?? DBNull.Value),
            ("$version", s.Version), ("$metadata", (object?)s.Metadata ?? DBNull.Value), ("$cost", s.Cost),
            ("$tokens_input", s.TokensInput), ("$tokens_output", s.TokensOutput), ("$tokens_reasoning", s.TokensReasoning),
            ("$tokens_cache_read", s.TokensCacheRead), ("$tokens_cache_write", s.TokensCacheWrite),
            ("$revert", (object?)s.Revert ?? DBNull.Value), ("$permission", (object?)s.Permission ?? DBNull.Value),
            ("$agent", (object?)s.Agent ?? DBNull.Value), ("$model", (object?)s.Model ?? DBNull.Value),
            ("$time_created", s.TimeCreated), ("$time_updated", s.TimeUpdated),
            ("$time_busy", (object?)s.TimeBusy ?? DBNull.Value), ("$time_idle", (object?)s.TimeIdle ?? DBNull.Value),
            ("$time_viewed", (object?)s.TimeViewed ?? DBNull.Value), ("$idle_outcome", (object?)s.IdleOutcome ?? DBNull.Value),
            ("$time_archived", (object?)s.TimeArchived ?? DBNull.Value), ("$time_suspended", (object?)s.TimeSuspended ?? DBNull.Value),
            ("$resume_attempts", s.ResumeAttempts), ("$doorbell", s.Doorbell ? 1 : 0));
    }

    public SessionRecord? GetSession(string id) => QueryOne(
        "SELECT * FROM session_v2 WHERE id=$id", ReadSession, ("$id", id));

    private static SessionRecord ReadSession(SqliteDataReader r) => new SessionRecord(
            r.GetString(r.GetOrdinal("id")), r.GetString(r.GetOrdinal("project_id")),
            N(r, "workspace_id"), N(r, "parent_id"), N(r, "fork_session_id"), N(r, "fork_boundary"),
            r.GetString(r.GetOrdinal("slug")), r.GetString(r.GetOrdinal("directory")), N(r, "path"),
            N(r, "title"), r.GetString(r.GetOrdinal("version")), N(r, "metadata"),
            r.GetDouble(r.GetOrdinal("cost")), r.GetInt64(r.GetOrdinal("tokens_input")),
            r.GetInt64(r.GetOrdinal("tokens_output")), r.GetInt64(r.GetOrdinal("tokens_reasoning")),
            r.GetInt64(r.GetOrdinal("tokens_cache_read")), r.GetInt64(r.GetOrdinal("tokens_cache_write")),
            N(r, "revert"), N(r, "permission"), N(r, "agent"), N(r, "model"),
            r.GetInt64(r.GetOrdinal("time_created")), r.GetInt64(r.GetOrdinal("time_updated")),
            L(r, "time_busy"), L(r, "time_idle"), L(r, "time_viewed"), N(r, "idle_outcome"),
            L(r, "time_archived"), L(r, "time_suspended"), r.GetInt32(r.GetOrdinal("resume_attempts")),
            r.GetInt32(r.GetOrdinal("doorbell")) != 0);

    public IReadOnlyList<SessionRecord> ListSessions(int? take = null) =>
        QueryAll("SELECT * FROM session_v2 WHERE substr(id, 1, 1) <> '_' ORDER BY time_updated DESC" +
                 (take is > 0 ? " LIMIT $take" : ""),
            ReadSession, take is > 0 ? [("$take", (object)take.Value)] : []);

    public bool DeleteSession(string id) => Run("DELETE FROM session_v2 WHERE id=$id", ("$id", id)) > 0;

    // ---------- Message / Part ----------
    public void InsertMessage(string id, string sessionId, string type, long seq, string data)
    {
        var now = Now();
        Run("""
            INSERT INTO session_message (id, session_id, type, seq, time_created, time_updated, data)
            VALUES ($id, $sid, $type, $seq, $now, $now, $data)
            ON CONFLICT(id) DO UPDATE SET type=$type, seq=$seq, time_updated=$now, data=$data
            """, ("$id", id), ("$sid", sessionId), ("$type", type), ("$seq", seq), ("$now", now), ("$data", data));
    }

    public IReadOnlyList<MessageRecord> ListMessages(string sessionId) => QueryAll(
        "SELECT id, session_id, type, seq, time_created, time_updated, data FROM session_message WHERE session_id=$sid ORDER BY seq",
        r => new MessageRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
            r.GetInt64(4), r.GetInt64(5), r.GetString(6)),
        ("$sid", sessionId));

    public void InsertPart(string messageId, string sessionId, int ordinal, string type, string data, string? callId = null)
    {
        var now = Now();
        Run("""
            INSERT INTO session_part (message_id, session_id, ordinal, type, call_id, time_created, time_updated, data)
            VALUES ($mid, $sid, $ord, $type, $call, $now, $now, $data)
            ON CONFLICT(message_id, ordinal) DO UPDATE SET type=$type, call_id=$call, time_updated=$now, data=$data
            """, ("$mid", messageId), ("$sid", sessionId), ("$ord", ordinal), ("$type", type),
            ("$call", (object?)callId ?? DBNull.Value), ("$now", now), ("$data", data));
    }

    public IReadOnlyList<PartRecord> ListParts(string messageId) => QueryAll(
        "SELECT message_id, session_id, ordinal, type, call_id, time_created, time_updated, data FROM session_part WHERE message_id=$mid ORDER BY ordinal",
        r => new PartRecord(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), N(r, 4),
            r.GetInt64(5), r.GetInt64(6), r.GetString(7)),
        ("$mid", messageId));

    // ---------- Session Inbox ----------
    public void EnqueueInbox(string id, string sessionId, string type, string payload, string delivery,
        bool wakeOnRestart = false, long? enqueuedSeq = null)
    {
        var seq = enqueuedSeq ?? NextEventSeq(sessionId);
        Run("""
            INSERT OR IGNORE INTO session_inbox (id, session_id, type, payload, delivery, wake_on_restart, enqueued_seq, time_created)
            VALUES ($id, $sid, $type, $payload, $delivery, $wake, $seq, $now)
            """, ("$id", id), ("$sid", sessionId), ("$type", type), ("$payload", payload),
            ("$delivery", delivery), ("$wake", wakeOnRestart ? 1 : 0), ("$seq", seq), ("$now", Now()));
    }

    public IReadOnlyList<InboxRecord> ListInbox(string sessionId) => QueryAll(
        "SELECT id, session_id, type, payload, delivery, wake_on_restart, enqueued_seq, time_created FROM session_inbox WHERE session_id=$sid ORDER BY enqueued_seq",
        r => new InboxRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetInt32(5) != 0, r.GetInt64(6), r.GetInt64(7)),
        ("$sid", sessionId));

    public bool DeleteInbox(string id) => Run("DELETE FROM session_inbox WHERE id=$id", ("$id", id)) > 0;

    public List<string> QueryInboxPayloads(string sessionId) =>
        QueryAll("SELECT payload FROM session_inbox WHERE session_id=$sid ORDER BY enqueued_seq",
            r => r.GetString(0), ("$sid", sessionId));

    // ---------- Durable Events (session-scoped) ----------
    public long NextEventSeq(string aggregateId)
    {
        Run("INSERT OR IGNORE INTO event_sequence (aggregate_id, seq) VALUES ($id, 0)", ("$id", aggregateId));
        Run("UPDATE event_sequence SET seq = seq + 1 WHERE aggregate_id=$id", ("$id", aggregateId));
        return Scalar<long>("SELECT seq FROM event_sequence WHERE aggregate_id=$id", ("$id", aggregateId));
    }

    public long AppendEvent(string aggregateId, string type, string data)
    {
        var seq = NextEventSeq(aggregateId);
        Run("INSERT INTO event (id, aggregate_id, seq, created, type, data) VALUES ($id, $agg, $seq, $created, $type, $data)",
            ("$id", Guid.NewGuid().ToString("N")), ("$agg", aggregateId), ("$seq", seq),
            ("$created", Now()), ("$type", type), ("$data", data));
        return seq;
    }

    public IReadOnlyList<EventRow> ReadEvents(string aggregateId, long afterSeq = 0) => QueryAll(
        "SELECT seq, aggregate_id, type, data, created FROM event WHERE aggregate_id=$agg AND seq>$after ORDER BY seq",
        r => new EventRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)),
        ("$agg", aggregateId), ("$after", afterSeq));

    // ---------- Instruction State / Blob ----------
    public void SaveInstructionState(string sessionId, long epochStart, long throughSeq, string initialValues, string currentValues) =>
        Run("""
            INSERT INTO instruction_state (session_id, epoch_start, through_seq, initial_values, current_values)
            VALUES ($sid, $epoch, $through, $initial, $current)
            ON CONFLICT(session_id) DO UPDATE SET epoch_start=$epoch, through_seq=$through,
                                                initial_values=$initial, current_values=$current
            """, ("$sid", sessionId), ("$epoch", epochStart), ("$through", throughSeq),
            ("$initial", initialValues), ("$current", currentValues));

    public InstructionStateRow? GetInstructionState(string sessionId) => QueryOne(
        "SELECT session_id, epoch_start, through_seq, initial_values, current_values FROM instruction_state WHERE session_id=$sid",
        r => new InstructionStateRow(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4)),
        ("$sid", sessionId));

    public void PutInstructionBlob(string hash, string? value) =>
        Run("INSERT OR REPLACE INTO instruction_blob (hash, value) VALUES ($hash, $value)",
            ("$hash", hash), ("$value", (object?)value ?? DBNull.Value));

    public string? GetInstructionBlob(string hash) =>
        Scalar<string?>("SELECT value FROM instruction_blob WHERE hash=$hash", ("$hash", hash));

    public void UpsertInstructionEntry(string sessionId, string key, string? value, bool removed)
    {
        var now = Now();
        Run("""
            INSERT INTO instruction_entry (session_id, key, value, removed, time_created, time_updated)
            VALUES ($sid, $key, $value, $removed, $now, $now)
            ON CONFLICT(session_id, key) DO UPDATE SET value=$value, removed=$removed, time_updated=$now
            """, ("$sid", sessionId), ("$key", key), ("$value", (object?)value ?? DBNull.Value),
            ("$removed", removed ? 1 : 0), ("$now", now));
    }

    public IReadOnlyList<InstructionEntryRow> ListInstructionEntries(string sessionId) => QueryAll(
        "SELECT session_id, key, value, removed, time_created, time_updated FROM instruction_entry WHERE session_id=$sid ORDER BY key",
        r => new InstructionEntryRow(r.GetString(0), r.GetString(1), N(r, 2), r.GetInt32(3) != 0, r.GetInt64(4), r.GetInt64(5)),
        ("$sid", sessionId));

    // ---------- Permission ----------
    public void AddPermission(string id, string projectId, string action, string resource)
    {
        var now = Now();
        Run("""
            INSERT INTO permission (id, project_id, action, resource, time_created, time_updated)
            VALUES ($id, $pid, $action, $resource, $now, $now)
            ON CONFLICT(id) DO UPDATE SET action=$action, resource=$resource, time_updated=$now
            """, ("$id", id), ("$pid", projectId), ("$action", action), ("$resource", resource), ("$now", now));
    }

    public IReadOnlyList<PermissionRow> ListPermissions(string projectId) => QueryAll(
        "SELECT id, project_id, action, resource, time_created, time_updated FROM permission WHERE project_id=$pid ORDER BY time_created",
        r => new PermissionRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5)),
        ("$pid", projectId));

    // ---------- Job (background work / recovery) ----------
    public void UpsertJob(JobRecord job) => Run("""
        INSERT INTO job (notification_id, id, session_id, child_session_id, kind, title, status, output, error, recovery, time_created, time_updated)
        VALUES ($nid, $id, $sid, $csid, $kind, $title, $status, $output, $error, $recovery, $created, $updated)
        ON CONFLICT(notification_id) DO UPDATE SET
            status=$status, output=$output, error=$error, recovery=$recovery, time_updated=$updated
        """,
        ("$nid", job.NotificationId), ("$id", job.Id), ("$sid", job.SessionId), ("$csid", (object?)job.ChildSessionId ?? DBNull.Value),
        ("$kind", job.Kind), ("$title", (object?)job.Title ?? DBNull.Value), ("$status", job.Status),
        ("$output", (object?)job.Output ?? DBNull.Value), ("$error", (object?)job.Error ?? DBNull.Value),
        ("$recovery", job.Recovery), ("$created", job.TimeCreated), ("$updated", job.TimeUpdated));

    public JobRecord? GetJob(string notificationId) => QueryOne(
        "SELECT notification_id, id, session_id, child_session_id, kind, title, status, output, error, recovery, time_created, time_updated FROM job WHERE notification_id=$nid",
        ReadJob, ("$nid", notificationId));

    public IReadOnlyList<JobRecord> ListJobs() => QueryAll(
        "SELECT notification_id, id, session_id, child_session_id, kind, title, status, output, error, recovery, time_created, time_updated FROM job ORDER BY time_created, notification_id",
        ReadJob);

    public void DeleteJob(string notificationId) =>
        Run("DELETE FROM job WHERE notification_id=$nid", ("$nid", notificationId));

    public void DeleteJobsBySession(string sessionId) =>
        Run("DELETE FROM job WHERE session_id=$sid OR child_session_id=$sid", ("$sid", sessionId));

    private static JobRecord ReadJob(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), N(r, 3), r.GetString(4),
        N(r, 5), r.GetString(6), N(r, 7), N(r, 8), r.GetString(9), r.GetInt64(10), r.GetInt64(11));

    // ---------- Migration from .opencode-net JSON files ----------
    /// <summary>
    /// 把现有 .opencode-net 文件存储（sessions/*.json、*.inbox.json、instruction_state.json、blobs）
    /// 导入结构化表；幂等，已存在的 ID 不重复写入。
    /// </summary>
    public int ImportFromWorkspace(string workspaceRoot)
    {
        var imported = 0;
        var projectId = "local:" + Path.GetFullPath(workspaceRoot);
        UpsertProject(projectId, Path.GetFullPath(workspaceRoot), Path.GetFileName(Path.GetFullPath(workspaceRoot)));
        AddProjectDirectory(projectId, Path.GetFullPath(workspaceRoot));

        var sessionsDir = Path.Combine(workspaceRoot, ".opencode-net", "sessions");
        if (Directory.Exists(sessionsDir))
        {
            foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.json"))
            {
                if (file.EndsWith(".inbox.json", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrEmpty(id)) continue;
                    var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    var created = root.TryGetProperty("createdAt", out var c) && c.ValueKind == JsonValueKind.String &&
                                  DateTimeOffset.TryParse(c.GetString(), out var dt) ? dt.ToUnixTimeMilliseconds() : Now();
                    var messages = root.TryGetProperty("messages", out var m) && m.ValueKind == JsonValueKind.Array ? m : default;
                    UpsertSession(new SessionRecord(
                        id, projectId, null, null, null, null, id, workspaceRoot, null, title, "v2",
                        null, 0, 0, 0, 0, 0, 0, null, null, "build", null,
                        created, Now(), null, null, null, null, null, null, 0, false));
                    imported++;
                    var seq = 0;
                    if (messages.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var msg in messages.EnumerateArray())
                        {
                            var mid = msg.TryGetProperty("id", out var midEl) && midEl.ValueKind == JsonValueKind.String
                                ? midEl.GetString()! : $"{id}:{++seq}";
                            InsertMessage(mid, id,
                                msg.TryGetProperty("role", out var role) ? role.GetString() ?? "user" : "user",
                                ++seq, msg.GetRawText());
                        }
                    }
                }
                catch (JsonException) { /* 跳过损坏文件 */ }
            }

            foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.inbox.json"))
            {
                var sid = Path.GetFileName(file).Replace(".inbox.json", "", StringComparison.OrdinalIgnoreCase);
                try
                {
                    var list = JsonSerializer.Deserialize<List<Core.Sessions.InboxItem>>(File.ReadAllText(file), FileOpts) ?? [];
                    foreach (var item in list)
                    {
                        EnsureSession(sid, workspaceRoot);
                        var seq = NextEventSeq(sid);
                        Run("""
                            INSERT OR IGNORE INTO session_inbox
                              (id, session_id, type, payload, delivery, wake_on_restart, enqueued_seq, time_created)
                            VALUES ($id, $sid, $type, $payload, $delivery, $wake, $seq, $at)
                            """,
                            ("$id", item.Id), ("$sid", sid), ("$type", item.Type.ToString()),
                            ("$payload", JsonSerializer.Serialize(item, FileOpts)),
                            ("$delivery", item.Delivery.ToString()), ("$wake", item.Resume ? 1 : 0),
                            ("$seq", seq), ("$at", item.EnqueuedAt.ToUnixTimeMilliseconds()));
                    }
                    imported += list.Count;
                }
                catch (JsonException) { /* 跳过损坏文件 */ }
            }
        }

        var statePath = Path.Combine(workspaceRoot, ".opencode-net", "instruction_state.json");
        if (File.Exists(statePath))
        {
            try
            {
                var state = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(statePath));
                if (state is not null)
                {
                    // instruction_state 外键指向 session_v2；用下划线保留 ID 承载旧版全局指令状态
                    const string owner = "_global_instructions";
                    var now = Now();
                    UpsertSession(new SessionRecord(owner, projectId, null, null, null, null, owner, workspaceRoot,
                        null, null, "v2", null, 0, 0, 0, 0, 0, 0, null, null, null, null,
                        now, now, null, null, null, null, null, null, 0, false));
                    var json = JsonSerializer.Serialize(state);
                    foreach (var (key, hash) in state)
                    {
                        UpsertInstructionEntry(owner, key, hash, false);
                        // blob 内容按 hash 从 BlobStore 目录读取
                        var blobDir = Path.Combine(workspaceRoot, ".opencode-net", "blobs");
                        var blobPath = Path.Combine(blobDir, hash);
                        PutInstructionBlob(hash, File.Exists(blobPath) ? File.ReadAllText(blobPath) : null);
                    }
                    SaveInstructionState(owner, 0, 0, json, json);
                    imported += state.Count;
                }
            }
            catch (JsonException) { /* 跳过损坏文件 */ }
        }
        return imported;
    }

    // ---------- ADO helpers ----------
    public int Run(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }

    public T? Scalar<T>(string sql, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        var result = cmd.ExecuteScalar();
        if (result is null or DBNull) return default;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target);
    }

    public T? QueryOne<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? read(reader) : default;
    }

    public List<T> QueryAll<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        var list = new List<T>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(read(reader));
        return list;
    }

    private static string? N(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static string? N(SqliteDataReader r, string name) => N(r, r.GetOrdinal(name));
    private static long? L(SqliteDataReader r, string name) => r.IsDBNull(r.GetOrdinal(name)) ? null : r.GetInt64(r.GetOrdinal(name));

    public void Dispose() => _conn.Dispose();
}
