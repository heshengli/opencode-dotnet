using System.Text.Json;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

/// <summary>对齐 origin/dev Drizzle 结构化数据库迁移的测试。</summary>
public sealed class DatabaseMigrationTests
{
    [Fact]
    public void Bootstrap_CreatesFullDrizzleSchemaAndIsIdempotent()
    {
        using var ws = new TempDir();
        var dbPath = Path.Combine(ws.Root, "opencode.db");

        var first = DatabaseMigrationRunner.Apply(dbPath);
        Assert.True(first.Bootstrapped);
        Assert.Equal(57, DatabaseMigrationRunner.SchemaStatements().Count);
        Assert.Equal(34, first.TableCount); // 33 张 Drizzle 表 + migration 日志表
        Assert.Equal(24, first.IndexCount); // 显式索引（不含 sqlite_autoindex）
        Assert.Equal(80, first.Applied.Count);
        Assert.Empty(first.Pending);
        Assert.Contains("session_v2", first.Tables);
        Assert.Contains("session_inbox", first.Tables);
        Assert.Contains("instruction_state", first.Tables);
        Assert.Contains("event", first.Tables);
        Assert.Contains("migration", first.Tables);

        var second = DatabaseMigrationRunner.Apply(dbPath);
        Assert.Equal(80, second.Applied.Count);
        Assert.Equal(34, second.TableCount);
        Assert.Empty(second.Pending);
    }

    [Fact]
    public void ApplyOnly_IncrementalMigrationRunsOnce()
    {
        using var ws = new TempDir();
        var dbPath = Path.Combine(ws.Root, "opencode.db");
        DatabaseMigrationRunner.Apply(dbPath);

        var migration = new DatabaseMigration("20261224130000_opencodenet_test", [
            "CREATE TABLE custom_marker (id TEXT PRIMARY KEY, note TEXT)",
            "INSERT INTO custom_marker (id, note) VALUES ('seed', 'ok')",
        ]);
        var a = DatabaseMigrationRunner.ApplyOnly(dbPath, [migration]);
        Assert.Contains("custom_marker", a.Tables);
        Assert.Contains("20261224130000_opencodenet_test", a.Applied);

        var b = DatabaseMigrationRunner.ApplyOnly(dbPath, [migration]);
        Assert.Contains("20261224130000_opencodenet_test", b.Applied);

        using var db = StructuredDatabase.Open(dbPath);
        Assert.Equal("ok", db.Scalar<string?>("SELECT note FROM custom_marker WHERE id='seed'"));
    }

    [Fact]
    public void Apply_RejectsForeignNonEmptyDatabase()
    {
        using var ws = new TempDir();
        var dbPath = Path.Combine(ws.Root, "foreign.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(DatabaseMigrationRunner.ConnectionString(dbPath)))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE foreign_table (id TEXT PRIMARY KEY)";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() => DatabaseMigrationRunner.Apply(dbPath));
    }

    [Fact]
    public void LegacyDrizzleJournal_IsSeeded()
    {
        using var ws = new TempDir();
        var dbPath = Path.Combine(ws.Root, "legacy.db");
        DatabaseMigrationRunner.Apply(dbPath);

        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(DatabaseMigrationRunner.ConnectionString(dbPath)))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE __drizzle_migrations (id INTEGER PRIMARY KEY, name TEXT, hash TEXT, created_at INTEGER);
                INSERT INTO __drizzle_migrations (name, created_at) VALUES ('20260127222353_familiar_lady_ursula', 1769552633000);
                DROP TABLE migration;
                """;
            cmd.ExecuteNonQuery();
        }

        var status = DatabaseMigrationRunner.Apply(dbPath);
        Assert.Contains("20260127222353_familiar_lady_ursula", status.Applied);
    }

    [Fact]
    public void StructuredCrud_CoversCoreAggregates()
    {
        using var ws = new TempDir();
        var dbPath = Path.Combine(ws.Root, "opencode.db");
        using var db = StructuredDatabase.Open(dbPath);

        db.SetKv("theme", "dark");
        Assert.Equal("dark", db.GetKv("theme"));

        db.UpsertWorkspace("ws1", "local", "{\"root\":\".\"}");
        Assert.Equal("local", db.GetWorkspace("ws1")?.Provider);

        db.UpsertProject("p1", ws.Root, "demo");
        db.AddProjectDirectory("p1", ws.Root, "primary");
        Assert.Equal("demo", db.GetProject("p1")?.Name);
        Assert.Single(db.ListProjectDirectories("p1"));

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.UpsertSession(new SessionRecord("s1", "p1", "ws1", null, null, null, "s1", ws.Root,
            null, "Hello", "v2", null, 0, 10, 20, 0, 0, 0, null, null, "build", "gpt-4",
            now, now, null, null, null, null, null, null, 0, true));
        var session = db.GetSession("s1");
        Assert.NotNull(session);
        Assert.Equal("Hello", session!.Title);
        Assert.True(session.Doorbell);
        Assert.Single(db.ListSessions());

        db.InsertMessage("m1", "s1", "user", 1, "{\"text\":\"hi\"}");
        db.InsertPart("m1", "s1", 0, "text", "{\"text\":\"hi\"}");
        Assert.Single(db.ListMessages("s1"));
        Assert.Equal("text", db.ListParts("m1")[0].Type);

        db.EnqueueInbox("i1", "s1", "User", "{\"text\":\"queued\"}", "steer", wakeOnRestart: true);
        Assert.Single(db.ListInbox("s1"));
        Assert.True(db.ListInbox("s1")[0].WakeOnRestart);

        var seq = db.AppendEvent("s1", "session.inbox.enqueued", "{\"id\":\"i1\"}");
        Assert.Equal(2, seq); // EnqueueInbox 消耗聚合序列 1，与 event.seq 共享
        Assert.Equal(3, db.AppendEvent("s1", "session.inbox.delivered", "{\"id\":\"i1\"}"));
        Assert.Single(db.ReadEvents("s1", afterSeq: 2));

        db.SaveInstructionState("s1", 0, 2, "{}", "{\"builtin\":\"abc\"}");
        Assert.Equal("{\"builtin\":\"abc\"}", db.GetInstructionState("s1")?.CurrentValues);
        db.PutInstructionBlob("abc", "be concise");
        Assert.Equal("be concise", db.GetInstructionBlob("abc"));
        db.UpsertInstructionEntry("s1", "AGENTS.md", "abc", false);
        Assert.Single(db.ListInstructionEntries("s1"));

        db.AddPermission("perm1", "p1", "allow", "read:*");
        Assert.Single(db.ListPermissions("p1"));

        Assert.True(db.DeleteSession("s1")); // 级联删除 message/part/inbox/instruction
        Assert.Empty(db.ListMessages("s1"));
        Assert.Empty(db.ListInbox("s1"));
        Assert.Null(db.GetInstructionState("s1"));
    }

    [Fact]
    public void ImportFromWorkspace_MigratesLegacyJsonFiles()
    {
        using var ws = new TempDir();
        ws.Write(".opencode-net/sessions/s1.json", """
            { "id": "s1", "title": "Imported Session", "createdAt": "2026-12-24T00:00:00Z",
              "messages": [ { "id": "m1", "role": "user", "text": "hello" } ] }
            """);
        ws.Write(".opencode-net/sessions/s1.inbox.json", """
            [ { "Id": "i1", "SessionId": "s1", "Type": "User", "Text": "pending prompt",
                "Delivery": "Steer", "Resume": true, "EnqueuedAt": "2026-12-24T00:00:00Z", "Status": "pending" } ]
            """);
        ws.Write(".opencode-net/instruction_state.json", """{ "builtin": "abc123" }""");
        ws.Write(".opencode-net/blobs/abc123", "be concise");

        using var db = StructuredDatabase.Open(Path.Combine(ws.Root, "opencode.db"));
        var count = db.ImportFromWorkspace(ws.Root);
        Assert.Equal(3, count);
        Assert.Equal("Imported Session", db.GetSession("s1")?.Title);
        Assert.Single(db.ListMessages("s1"));
        Assert.Single(db.ListInbox("s1"));
        Assert.Contains("abc123", db.GetInstructionState("_global_instructions")?.CurrentValues ?? "");
        Assert.Equal("be concise", db.GetInstructionBlob("abc123"));

        db.ImportFromWorkspace(ws.Root); // 幂等：数据不重复
        Assert.Single(db.ListSessions());
        Assert.Single(db.ListMessages("s1"));
        Assert.Single(db.ListInbox("s1"));
    }

    [Fact]
    public async Task Cli_DebugDb_StatusSchemaTablesAndImport()
    {
        using var ws = new TempDir();
        ws.Write(".opencode-net/sessions/s1.json", """{ "id": "s1", "title": "CLI DB" }""");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, await OpenCodeNet.Cli.Commands.ExtendedCommands.ExecuteAsync(
            "debug", ["db", "status"], ws.Root, stdout, stderr));
        using var status = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(34, status.RootElement.GetProperty("tables").GetInt32());
        Assert.Equal(80, status.RootElement.GetProperty("applied").GetInt32());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.ExtendedCommands.ExecuteAsync(
            "debug", ["db", "schema"], ws.Root, stdout, stderr));
        Assert.Contains("CREATE TABLE `session_v2`", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.ExtendedCommands.ExecuteAsync(
            "debug", ["db", "tables"], ws.Root, stdout, stderr));
        Assert.Contains("session_inbox", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.ExtendedCommands.ExecuteAsync(
            "debug", ["db", "import"], ws.Root, stdout, stderr));
        Assert.Contains("已导入", stdout.ToString());
        using var db = StructuredDatabase.Open(Path.Combine(ws.Root, ".opencode-net", "opencode.db"));
        Assert.Equal("CLI DB", db.GetSession("s1")?.Title);
    }

    [Fact]
    public async Task Client_DebugApi_DbEndpoints()
    {
        var handler = new RecordingDbHandler();
        var client = new OpenCodeNet.Client.OpenCodeClient("http://127.0.0.1:4096", new HttpClient(handler));
        _ = await client.Debug.DbStatusAsync();
        var schema = await client.Debug.DbSchemaAsync();
        _ = await client.Debug.DbImportAsync();

        Assert.Contains("api/debug/db", handler.Paths);
        Assert.Contains("CREATE TABLE", schema);
        Assert.Contains(handler.Paths, p => p == "api/debug/db/import");
    }

    private sealed class RecordingDbHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath.TrimStart('/'));
            var content = request.RequestUri.AbsolutePath.EndsWith("/schema")
                ? "CREATE TABLE `session_v2` (id TEXT PRIMARY KEY)"
                : "{\"imported\":1}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(content),
            });
        }
    }
}
