using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;

namespace OpenCodeNet.Persistence;

/// <summary>一条声明式 SQL 迁移（对齐 DatabaseMigration.Declarative）。</summary>
public sealed record DatabaseMigration(string Id, IReadOnlyList<string> Statements);

public sealed record DatabaseMigrationStatus(
    bool Bootstrapped,
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Pending,
    IReadOnlyList<string> Tables,
    IReadOnlyList<string> Indexes)
{
    public int TableCount => Tables.Count;
    public int IndexCount => Indexes.Count;
}

/// <summary>
/// 结构化数据库迁移引擎（对齐 packages/core/src/database/migration.ts）：
/// - 空库 bootstrap：执行 Drizzle 生成的 schema.gen.sql（33 表 + 56 索引），并把 80 个上游迁移 ID
///   记入 `migration` 日志，避免历史迁移重复执行；
/// - 非空库增量升级：按 `migration` 日志幂等应用待执行迁移；
/// - 兼容旧 `__drizzle_migrations` journal：首次读取时播种到 `migration` 表。
/// </summary>
public static class DatabaseMigrationRunner
{
    private const string SchemaResource = "OpenCodeNet.Persistence.Migrations.schema.gen.sql";
    private const string IdsResource = "OpenCodeNet.Persistence.Migrations.migration.ids.txt";

    private static readonly Lazy<string> LazySchema = new(() => ReadResource(SchemaResource));
    private static readonly Lazy<IReadOnlyList<string>> LazyIds = new(() =>
        ReadResource(IdsResource).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !x.StartsWith('#')).ToArray());

    /// <summary>Drizzle 完整最终 schema（33 表 + 56 索引）。</summary>
    public static string SchemaGenSql => LazySchema.Value;

    /// <summary>上游 80 个 Drizzle 迁移 ID（对齐 migration.gen.ts）。</summary>
    public static IReadOnlyList<string> DrizzleMigrationIds => LazyIds.Value;

    /// <summary>schema.gen.sql 的逐条 DDL 语句。</summary>
    public static IReadOnlyList<string> SchemaStatements() =>
        SchemaGenSql.Split(";\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.TrimEnd(';', '\r', '\n', ' ').Trim())
            .Where(s => s.Length > 0)
            .ToArray();

    public static string ConnectionString(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return new SqliteConnectionStringBuilder { DataSource = full }.ToString();
    }

    /// <summary>读取当前迁移状态（不修改数据库）。</summary>
    public static DatabaseMigrationStatus Status(string databasePath, IEnumerable<DatabaseMigration>? extra = null)
    {
        using var conn = new SqliteConnection(ConnectionString(databasePath));
        conn.Open();
        var tables = QueryStrings(conn, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        var indexes = QueryStrings(conn, "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        var applied = TableExists(conn, "migration")
            ? QueryStrings(conn, "SELECT id FROM migration ORDER BY id")
            : [];

        var all = DrizzleMigrationIds.Concat((extra ?? []).Select(m => m.Id)).Distinct(StringComparer.Ordinal).ToArray();
        var appliedSet = applied.ToHashSet(StringComparer.Ordinal);
        var pending = all.Where(id => !appliedSet.Contains(id)).ToArray();
        return new DatabaseMigrationStatus(applied.Count > 0, applied, pending, tables, indexes);
    }

    /// <summary>
    /// 打开或初始化结构化数据库：空库 bootstrap，已有库按 migration 日志增量升级。
    /// </summary>
    public static DatabaseMigrationStatus Apply(string databasePath, IEnumerable<DatabaseMigration>? extra = null)
    {
        var extras = (extra ?? []).ToList();
        using var conn = new SqliteConnection(ConnectionString(databasePath));
        conn.Open();

        var tables = QueryStrings(conn,
            "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND substr(name, 1, 1) <> '_'");
        var hasMigrationTable = TableExists(conn, "migration");

        if (tables.Count == 0)
        {
            // 空库：一次性建最终 schema，并把全部上游迁移 ID 记为已完成（对齐 migration.ts apply）
            using var tx = conn.BeginTransaction();
            foreach (var statement in SchemaStatements())
                Execute(conn, tx, statement);
            Execute(conn, tx, "CREATE TABLE migration (id TEXT PRIMARY KEY, time_completed INTEGER NOT NULL)");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var id in DrizzleMigrationIds.Concat(extras.Select(m => m.Id)).Distinct(StringComparer.Ordinal))
                Execute(conn, tx, "INSERT OR IGNORE INTO migration (id, time_completed) VALUES ($id, $at)",
                    ("$id", id), ("$at", now));
            tx.Commit();
        }
        else
        {
            // 已有库：兼容旧 __drizzle_migrations journal，然后增量应用 extras
            if (!hasMigrationTable)
            {
                if (TableExists(conn, "__drizzle_migrations"))
                    SeedLegacyJournal(conn);
                else if (!tables.Contains("session") && !tables.Contains("session_v2"))
                    throw new InvalidOperationException(
                        "数据库非空且无 session/session_v2 表，拒绝 bootstrap 以避免破坏现有数据；请使用 ApplyOnly。");
                else
                    Execute(conn, null, "CREATE TABLE migration (id TEXT PRIMARY KEY, time_completed INTEGER NOT NULL)");
            }
            ApplyOnlyCore(conn, extras);
        }
        return Status(databasePath, extras);
    }

    /// <summary>仅按 migration 日志增量应用给定迁移（不执行 bootstrap）。</summary>
    public static DatabaseMigrationStatus ApplyOnly(string databasePath, IEnumerable<DatabaseMigration> migrations)
    {
        var list = migrations.ToList();
        using var conn = new SqliteConnection(ConnectionString(databasePath));
        conn.Open();
        if (!TableExists(conn, "migration"))
            Execute(conn, null, "CREATE TABLE migration (id TEXT PRIMARY KEY, time_completed INTEGER NOT NULL)");
        ApplyOnlyCore(conn, list);
        return Status(databasePath, list);
    }

    private static void ApplyOnlyCore(SqliteConnection conn, IReadOnlyList<DatabaseMigration> migrations)
    {
        var completed = QueryStrings(conn, "SELECT id FROM migration").ToHashSet(StringComparer.Ordinal);
        foreach (var m in migrations)
        {
            if (completed.Contains(m.Id)) continue;
            using var tx = conn.BeginTransaction();
            foreach (var statement in m.Statements)
                Execute(conn, tx, statement);
            Execute(conn, tx, "INSERT INTO migration (id, time_completed) VALUES ($id, $at)",
                ("$id", m.Id), ("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            tx.Commit();
            completed.Add(m.Id);
        }
    }

    /// <summary>从旧 __drizzle_migrations journal 播种 migration 表（对齐 migration.ts applyOnly）。</summary>
    private static void SeedLegacyJournal(SqliteConnection conn)
    {
        Execute(conn, null, "CREATE TABLE IF NOT EXISTS migration (id TEXT PRIMARY KEY, time_completed INTEGER NOT NULL)");
        var cols = QueryStrings(conn, "SELECT name FROM pragma_table_info('__drizzle_migrations')");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (cols.Contains("name"))
        {
            Execute(conn, null, """
                INSERT OR IGNORE INTO migration (id, time_completed)
                SELECT name, $at FROM __drizzle_migrations WHERE name IS NOT NULL
                """, ("$at", now));
        }
        else
        {
            // 旧 journal 可能只有 created_at，按时间戳前缀匹配迁移 ID
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT created_at FROM __drizzle_migrations WHERE created_at IS NOT NULL";
            using var reader = cmd.ExecuteReader();
            var timestamps = new List<long>();
            while (reader.Read()) timestamps.Add(reader.GetInt64(0));
            reader.Close();
            foreach (var ts in timestamps)
            {
                var prefix = DateTimeOffset.FromUnixTimeMilliseconds(ts).ToUniversalTime().ToString("yyyyMMddHHmmss");
                var match = DrizzleMigrationIds.FirstOrDefault(id => id.StartsWith(prefix + "_", StringComparison.Ordinal));
                if (match is null) continue;
                Execute(conn, null, "INSERT OR IGNORE INTO migration (id, time_completed) VALUES ($id, $at)",
                    ("$id", match), ("$at", now));
            }
        }
    }

    private static bool TableExists(SqliteConnection conn, string name) =>
        QueryStrings(conn, "SELECT name FROM sqlite_master WHERE type='table' AND name=$name", ("$name", name)).Count > 0;

    private static List<string> QueryStrings(SqliteConnection conn, string sql, params (string Name, object Value)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        var result = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }

    private static void Execute(SqliteConnection conn, SqliteTransaction? tx, string sql,
        params (string Name, object Value)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (tx is not null) cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static string ReadResource(string name)
    {
        var assembly = typeof(DatabaseMigrationRunner).Assembly;
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"嵌入式资源缺失: {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
