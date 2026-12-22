using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OpenCodeNet.Persistence;

/// <summary>
/// 事件长期归档：按 seq 水位把旧事件从活动表搬到归档表，并保留 watermark。
/// 活动表保持小；ReadAllEventsAsync 可跨归档重放完整历史。
/// </summary>
public sealed class SqliteEventArchiver
{
    private readonly string _connectionString;

    public SqliteEventArchiver(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = full }.ToString();
    }

    public async Task<ArchiveResult> ArchiveAsync(
        string sessionId,
        int keepRecent = 100,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        using var tx = connection.BeginTransaction();

        var maxSeq = ToLong(await ScalarAsync(connection, tx, "SELECT MAX(seq) FROM run_events WHERE session_id=$session", cancellationToken, ("$session", sessionId)));
        var lastArchived = ToLong(await ScalarAsync(connection, tx, "SELECT last_seq FROM run_archive_watermark WHERE session_id=$session", cancellationToken, ("$session", sessionId)));
        var cutoff = maxSeq - Math.Max(0, keepRecent);
        if (cutoff <= lastArchived)
            return new ArchiveResult(sessionId, 0, lastArchived, cutoff);

        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var archived = await ExecuteAsync(connection, tx, """
            INSERT INTO run_events_archive (seq, session_id, aggregate_id, type, version, payload, at, archived_at)
            SELECT seq, session_id, aggregate_id, type, version, payload, at, $now
            FROM run_events
            WHERE session_id=$session AND seq > $last AND seq <= $cutoff
            """, cancellationToken,
            ("$session", sessionId),
            ("$last", lastArchived),
            ("$cutoff", cutoff),
            ("$now", now));

        await ExecuteAsync(connection, tx, """
            DELETE FROM run_events
            WHERE session_id=$session AND seq <= $cutoff
            """, cancellationToken,
            ("$session", sessionId),
            ("$cutoff", cutoff));

        await ExecuteAsync(connection, tx, """
            INSERT INTO run_archive_watermark (session_id, last_seq, updated_at)
            VALUES ($session, $cutoff, $now)
            ON CONFLICT(session_id) DO UPDATE SET last_seq=$cutoff, updated_at=$now
            """, cancellationToken,
            ("$session", sessionId),
            ("$cutoff", cutoff),
            ("$now", now));

        await ExecuteAsync(connection, tx, """
            INSERT INTO run_events (session_id, aggregate_id, type, version, payload, at)
            VALUES ($session, $session, 'run.archived', 1, $payload, $now)
            """, cancellationToken,
            ("$session", sessionId),
            ("$payload", JsonSerializer.Serialize(new { cutoff, archived })),
            ("$now", now));

        tx.Commit();
        return new ArchiveResult(sessionId, archived, cutoff, cutoff);
    }

    public async Task<CompactionResult> CompactAsync(
        string sessionId,
        int keepRecent = 100,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);

        var all = await ReadAllEventsAsync(sessionId, cancellationToken);
        var previous = await ReadSnapshotAsync(sessionId, cancellationToken);
        var maxSeq = all.Count == 0 ? 0 : all.Max(e => e.Seq);
        var cutoff = Math.Max(previous?.Seq ?? 0, maxSeq - Math.Max(0, keepRecent));
        if (cutoff <= (previous?.Seq ?? 0))
            return new CompactionResult(sessionId, false, cutoff, previous?.Seq ?? 0);

        var state = RunProjector.Project(sessionId, all.Where(e => e.Seq <= cutoff));
        var snapshot = new RunSnapshot(
            sessionId,
            cutoff,
            JsonSerializer.Serialize(state),
            DateTimeOffset.UtcNow);

        using var tx = connection.BeginTransaction();
        await ExecuteAsync(connection, tx, """
            INSERT INTO run_snapshots (session_id, seq, state_json, at)
            VALUES ($session, $seq, $state, $at)
            ON CONFLICT(session_id) DO UPDATE SET seq=$seq, state_json=$state, at=$at
            """, cancellationToken,
            ("$session", sessionId),
            ("$seq", cutoff),
            ("$state", snapshot.StateJson),
            ("$at", snapshot.At.UtcDateTime.ToString("O")));

        await ExecuteAsync(connection, tx, """
            DELETE FROM run_events_archive
            WHERE session_id=$session AND seq <= $seq
            """, cancellationToken,
            ("$session", sessionId),
            ("$seq", cutoff));

        await ExecuteAsync(connection, tx, """
            INSERT INTO run_events (session_id, aggregate_id, type, version, payload, at)
            VALUES ($session, $session, 'run.compacted', 1, $payload, $at)
            """, cancellationToken,
            ("$session", sessionId),
            ("$payload", JsonSerializer.Serialize(new { cutoff, status = state.Status })),
            ("$at", DateTimeOffset.UtcNow.UtcDateTime.ToString("O")));
        tx.Commit();

        return new CompactionResult(sessionId, true, cutoff, previous?.Seq ?? 0);
    }

    public async Task<RunSnapshot?> ReadSnapshotAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT session_id, seq, state_json, at
            FROM run_snapshots
            WHERE session_id=$session
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new RunSnapshot(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3)));
    }

    public async Task<SessionRunState> ReplayAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await ReadSnapshotAsync(sessionId, cancellationToken);
        var events = await ReadAllEventsAsync(sessionId, cancellationToken);
        return RunProjector.Project(
            sessionId,
            events.Where(e => e.Seq > (snapshot?.Seq ?? 0)),
            snapshot: snapshot);
    }

    public async Task<IReadOnlyList<RunEventRecord>> ReadAllEventsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);

        var events = new List<RunEventRecord>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT seq, aggregate_id, type, version, payload, at
            FROM (
                SELECT seq, aggregate_id, type, version, payload, at FROM run_events_archive WHERE session_id=$session
                UNION ALL
                SELECT seq, aggregate_id, type, version, payload, at FROM run_events WHERE session_id=$session
            )
            ORDER BY seq
            """;
        command.Parameters.AddWithValue("$session", sessionId);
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
            CREATE TABLE IF NOT EXISTS run_events_archive (
                seq INTEGER PRIMARY KEY,
                session_id TEXT NOT NULL,
                aggregate_id TEXT NOT NULL,
                type TEXT NOT NULL,
                version INTEGER NOT NULL,
                payload TEXT NOT NULL,
                at TEXT NOT NULL,
                archived_at TEXT NOT NULL
            )
            """, cancellationToken);

        await ExecuteAsync(connection, null, """
            CREATE TABLE IF NOT EXISTS run_archive_watermark (
                session_id TEXT PRIMARY KEY,
                last_seq INTEGER NOT NULL,
                updated_at TEXT NOT NULL
            )
            """, cancellationToken);

        await ExecuteAsync(connection, null, """
            CREATE TABLE IF NOT EXISTS run_snapshots (
                session_id TEXT PRIMARY KEY,
                seq INTEGER NOT NULL,
                state_json TEXT NOT NULL,
                at TEXT NOT NULL
            )
            """, cancellationToken);
    }

    private static long ToLong(object? value) => value is long l ? l : 0;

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

    private static async Task<object?> ScalarAsync(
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
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}

public sealed record ArchiveResult(string SessionId, int Archived, long LastArchivedSeq, long Cutoff);
public sealed record CompactionResult(string SessionId, bool Changed, long Seq, long PreviousSeq);
