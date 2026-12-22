using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCodeNet.Core.Loop;

namespace OpenCodeNet.Persistence;

public sealed record RunEventRecord(
    long Seq,
    string AggregateId,
    string Type,
    int Version,
    string Payload,
    DateTimeOffset At);

/// <summary>
/// 基于 SQLite 的运行事件存储：inbox + doorbell claim + append-only 事件流。
/// 对应 OpenCode doorbell.ts 的三态门铃与 durable event/outbox 的教学版。
/// </summary>
public sealed class SqliteRunEventStore : IRunEventStore
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;

    public SqliteRunEventStore(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = full }.ToString();
        DatabasePath = full;
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await UpsertDoorbellAsync(connection, sessionId, false, false, null, cancellationToken);
    }

    public async Task<RunRequest> EnqueueAsync(RunRequest request, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        using var tx = connection.BeginTransaction();

        await ExecuteAsync(connection, tx, """
            INSERT INTO run_inbox (id, session_id, text, delivery, enqueued_at, status)
            VALUES ($id, $session, $text, $delivery, $at, 'pending')
            ON CONFLICT(id) DO UPDATE SET status='pending'
            """, cancellationToken,
            ("$id", request.Id),
            ("$session", request.SessionId),
            ("$text", request.Text),
            ("$delivery", (int)request.Delivery),
            ("$at", request.EnqueuedAt.UtcDateTime.ToString("O")));

        await UpsertDoorbellAsync(connection, request.SessionId, true, null, tx, cancellationToken);
        await AppendEventAsync(connection, tx, request.SessionId, "run.enqueued", new
        {
            request.Id,
            request.Delivery,
            request.Text,
        }, request.Id, cancellationToken);
        tx.Commit();
        return request;
    }

    public async Task MarkDeliveredAsync(string requestId, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        using var tx = connection.BeginTransaction();

        var sessionId = await ScalarAsync(connection, tx, "SELECT session_id FROM run_inbox WHERE id=$id", cancellationToken, ("$id", requestId));
        await ExecuteAsync(connection, tx, "UPDATE run_inbox SET status='delivered' WHERE id=$id", cancellationToken, ("$id", requestId));

        if (sessionId is not null)
            await AppendEventAsync(connection, tx, sessionId, "run.delivered", new { requestId, ownerId = "legacy" }, requestId, cancellationToken, EventVersions.Delivered);
        tx.Commit();
    }

    public async Task<bool> TryDeliverAsync(
        string requestId,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        using var tx = connection.BeginTransaction();

        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var affected = await ExecuteAsync(connection, tx, """
            UPDATE run_inbox
            SET status='delivered', owner_id=$owner, delivered_at=$at
            WHERE id=$id AND status='pending'
            """, cancellationToken,
            ("$id", requestId),
            ("$owner", ownerId),
            ("$at", now));

        if (affected == 0)
        {
            tx.Rollback();
            return false;
        }

        var sessionId = await ScalarAsync(connection, tx, "SELECT session_id FROM run_inbox WHERE id=$id", cancellationToken, ("$id", requestId));
        if (sessionId is not null)
            await AppendEventAsync(connection, tx, sessionId, "run.delivered", new { requestId, ownerId }, requestId, cancellationToken, EventVersions.Delivered);
        tx.Commit();
        return true;
    }

    public async Task MarkCancelledAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        using var tx = connection.BeginTransaction();

        await ExecuteAsync(connection, tx, "UPDATE run_inbox SET status='cancelled' WHERE session_id=$session AND status='pending'",
            cancellationToken, ("$session", sessionId));
        await UpsertDoorbellAsync(connection, sessionId, false, false, tx, cancellationToken);
        await AppendEventAsync(connection, tx, sessionId, "run.cancelled", new { }, sessionId, cancellationToken);
        tx.Commit();
    }

    public Task ClaimAsync(string sessionId, CancellationToken cancellationToken = default) =>
        TryClaimAsync(sessionId, "legacy", TimeSpan.FromMinutes(5), cancellationToken);

    public async Task<bool> TryClaimAsync(
        string sessionId,
        string ownerId,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        using var tx = connection.BeginTransaction();

        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var until = DateTimeOffset.UtcNow.Add(lease).UtcDateTime.ToString("O");
        var affected = await ExecuteAsync(connection, tx, """
            UPDATE run_doorbell
            SET claimed=1, owner_id=$owner, lease_until=$until, ringing=0, updated_at=$at
            WHERE session_id=$session
              AND (claimed=0 OR lease_until IS NULL OR lease_until < $now OR owner_id=$owner)
            """, cancellationToken,
            ("$session", sessionId),
            ("$owner", ownerId),
            ("$until", until),
            ("$now", now),
            ("$at", now));

        if (affected > 0)
            await AppendEventAsync(connection, tx, sessionId, "run.claimed", new { ownerId, leaseUntil = until }, sessionId, cancellationToken, EventVersions.Claimed);
        tx.Commit();
        return affected > 0;
    }

    public async Task IdleAsync(
        string sessionId,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        using var tx = connection.BeginTransaction();
        await ExecuteAsync(connection, tx, """
            UPDATE run_doorbell
            SET claimed=0, owner_id=NULL, lease_until=NULL, ringing=0, updated_at=$at
            WHERE session_id=$session AND owner_id=$owner
            """, cancellationToken,
            ("$session", sessionId),
            ("$owner", ownerId),
            ("$at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O")));
        await AppendEventAsync(connection, tx, sessionId, "run.idle", new { ownerId }, sessionId, cancellationToken, EventVersions.Idle);
        tx.Commit();
    }

    public async Task IdleAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        using var tx = connection.BeginTransaction();
        await UpsertDoorbellAsync(connection, sessionId, false, false, tx, cancellationToken);
        await AppendEventAsync(connection, tx, sessionId, "run.idle", new { ownerId = "legacy" }, sessionId, cancellationToken, EventVersions.Idle);
        tx.Commit();
    }

    public async Task<IReadOnlyList<RunRequest>> RecoverAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        using var tx = connection.BeginTransaction();

        // 崩溃恢复：孤儿 claim 恢复为响铃，让新消费者重新接管。
        await ExecuteAsync(connection, tx, """
            UPDATE run_doorbell
            SET ringing=1, claimed=0, owner_id=NULL, lease_until=NULL, updated_at=$at
            WHERE session_id=$session AND claimed=1
            """, cancellationToken,
            ("$session", sessionId),
            ("$at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O")));
        await AppendEventAsync(connection, tx, sessionId, "run.recovered", new { ownerId = (string?)null, leaseUntil = (string?)null }, sessionId, cancellationToken, EventVersions.Recovered);

        var requests = new List<RunRequest>();
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT id, session_id, text, delivery, enqueued_at
            FROM run_inbox
            WHERE session_id=$session AND status='pending'
            ORDER BY enqueued_at ASC
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            requests.Add(new RunRequest(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                (RunDelivery)reader.GetInt32(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        }
        tx.Commit();
        return requests;
    }

    public async Task AppendEventAsync(
        string sessionId,
        string type,
        string payloadJson,
        int version = 1,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await AppendEventAsync(connection, null, sessionId, type, payloadJson, sessionId, cancellationToken, version);
    }

    public async Task<IReadOnlyList<RunEventRecord>> ReadEventsAsync(
        string sessionId,
        long afterSeq = 0,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);

        var events = new List<RunEventRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT seq, aggregate_id, type, version, payload, at
            FROM run_events
            WHERE session_id=$session AND seq > $after
            ORDER BY seq
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$after", afterSeq);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            events.Add(new RunEventRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5))));
        return events;
    }

    private SqliteConnection Open() => new(_connectionString);

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, null, """
            CREATE TABLE IF NOT EXISTS run_events (
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                aggregate_id TEXT NOT NULL,
                type TEXT NOT NULL,
                version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                at TEXT NOT NULL
            )
            """, cancellationToken);

        await ExecuteAsync(connection, null, """
            CREATE TABLE IF NOT EXISTS run_inbox (
                id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                text TEXT NOT NULL,
                delivery INTEGER NOT NULL,
                enqueued_at TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                owner_id TEXT NULL,
                delivered_at TEXT NULL
            )
            """, cancellationToken);

        await EnsureColumnAsync(connection, "run_inbox", "owner_id", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "run_inbox", "delivered_at", "TEXT NULL", cancellationToken);

        await ExecuteAsync(connection, null, """
            CREATE TABLE IF NOT EXISTS run_doorbell (
                session_id TEXT PRIMARY KEY,
                ringing INTEGER NOT NULL DEFAULT 0,
                claimed INTEGER NOT NULL DEFAULT 0,
                owner_id TEXT NULL,
                lease_until TEXT NULL,
                updated_at TEXT NOT NULL
            )
            """, cancellationToken);

        await EnsureColumnAsync(connection, "run_doorbell", "owner_id", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "run_doorbell", "lease_until", "TEXT NULL", cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string declaration,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var exists = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                exists = true;
                break;
            }
        }
        if (exists) return;
        await ExecuteAsync(connection, null, $"ALTER TABLE {table} ADD COLUMN {column} {declaration}", cancellationToken);
    }

    private static async Task UpsertDoorbellAsync(
        SqliteConnection connection,
        string sessionId,
        bool ringing,
        bool? claimed,
        SqliteTransaction? tx,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        if (claimed is null)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO run_doorbell (session_id, ringing, claimed, updated_at)
                VALUES ($session, $ringing, 0, $at)
                ON CONFLICT(session_id) DO UPDATE SET ringing=$ringing, updated_at=$at
                """, cancellationToken,
                ("$session", sessionId),
                ("$ringing", ringing ? 1 : 0),
                ("$at", now));
        }
        else
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO run_doorbell (session_id, ringing, claimed, updated_at)
                VALUES ($session, $ringing, $claimed, $at)
                ON CONFLICT(session_id) DO UPDATE SET ringing=$ringing, claimed=$claimed, updated_at=$at
                """, cancellationToken,
                ("$session", sessionId),
                ("$ringing", ringing ? 1 : 0),
                ("$claimed", claimed.Value ? 1 : 0),
                ("$at", now));
        }
    }

    private static Task AppendEventAsync(
        SqliteConnection connection,
        SqliteTransaction? tx,
        string sessionId,
        string type,
        object payload,
        string aggregateId,
        CancellationToken cancellationToken,
        int version = 1) =>
        AppendEventAsync(connection, tx, sessionId, type, JsonSerializer.Serialize(payload, JsonOpts), aggregateId, cancellationToken, version);

    private static async Task AppendEventAsync(
        SqliteConnection connection,
        SqliteTransaction? tx,
        string sessionId,
        string type,
        string payloadJson,
        string aggregateId,
        CancellationToken cancellationToken,
        int version = 1) =>
        await ExecuteAsync(connection, tx, """
            INSERT INTO run_events (session_id, aggregate_id, type, version, payload, at)
            VALUES ($session, $aggregate, $type, $version, $payload, $at)
            """, cancellationToken,
            ("$session", sessionId),
            ("$aggregate", aggregateId),
            ("$type", type),
            ("$version", version),
            ("$payload", payloadJson),
            ("$at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O")));

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? tx,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> ScalarAsync(
        SqliteConnection connection,
        SqliteTransaction? tx,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result as string;
    }
}
