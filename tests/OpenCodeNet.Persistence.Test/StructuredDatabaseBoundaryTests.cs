using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 Drizzle schema.gen.ts 的 CRUD/事务/序列/级联契约边界。</summary>
public sealed class StructuredDatabaseBoundaryTests
{
    private static StructuredDatabase Open(TempDir ws) =>
        StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root), workspaceRoot: ws.Root);

    private static SessionRecord Sess(string id, string projectId = "p1") => new(
        id, projectId, null, null, null, null, id, "/ws", null, "title", "v2", null,
        0, 0, 0, 0, 0, 0, null, null, "build", null,
        100, 100, null, null, null, null, null, null, 0, false);

    private static JobRecord Job(string nid, string sid, string status = "running") => new(
        nid, "job-" + nid, sid, null, "shell", "title", status, null, null,
        """{"type":"shell"}""", 100, 100);

    [Fact]
    public void InTransaction_RollsBackOnThrow_AndSupportsNesting()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.UpsertProject("p1", ws.Root);

        Assert.Throws<InvalidOperationException>(() => db.InTransaction<int>(() =>
        {
            db.SetKv("k", "v");
            db.InTransaction<object?>(() => { db.SetKv("nested", "n"); return null; });
            throw new InvalidOperationException("rollback");
        }));
        Assert.Null(db.GetKv("k"));
        Assert.Null(db.GetKv("nested"));

        var value = db.InTransaction(() =>
        {
            db.SetKv("k", "committed");
            return db.InTransaction(() => { db.SetKv("nested", "n"); return 42; });
        });
        Assert.Equal(42, value);
        Assert.Equal("committed", db.GetKv("k"));
        Assert.Equal("n", db.GetKv("nested"));
    }

    [Fact]
    public void EnsureGlobalInstructionOwner_AndEnsureSession_AreIdempotent()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.EnsureGlobalInstructionOwner(ws.Root);
        db.EnsureGlobalInstructionOwner(ws.Root);
        db.EnsureSession("s1", ws.Root);
        db.EnsureSession("s1", ws.Root);
        db.EnsureSession("", ws.Root);

        Assert.NotNull(db.GetSession("_global_instructions"));
        Assert.Equal("build", db.GetSession("s1")?.Agent);
        Assert.Single(db.ListSessions()); // ListSessions 过滤 '_' 开头的全局所有者会话
        Assert.Contains(ws.Root, db.ListProjectDirectories("local:" + Path.GetFullPath(ws.Root)));
    }

    [Fact]
    public void Project_UpsertDiscoveredArchiveWorktrees_AndListing()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.UpsertProjectDiscovered("p1", "/repo", "git");
        Assert.Equal("git", db.GetProject("p1")?.Vcs);
        Assert.True(db.GetProject("p1")?.TimeActive > 0);

        // 仅 VCS 变化时更新，不覆盖其它字段
        db.UpsertProject(new ProjectRecord("p1", "/repo", "git", "Keep Name", null, null, "#fff",
            10, 20, 30, 40, null, "[]", null));
        db.UpsertProjectDiscovered("p1", "/repo", "git");
        Assert.Equal("Keep Name", db.GetProject("p1")?.Name);
        db.UpsertProjectDiscovered("p1", "/repo", null);
        Assert.Null(db.GetProject("p1")?.Vcs);

        db.AddWorktree("p1", "/wt-b");
        db.AddWorktree("p1", "/wt-a", "clone");
        db.AddWorktree("p1", "/wt-a");
        Assert.Equal(["/wt-a", "/wt-b"], db.ListWorktrees("p1"));

        db.ArchiveProject("p1", 999);
        Assert.Equal(999, db.GetProject("p1")?.TimeArchived);
        db.ArchiveProject("p1", null);
        Assert.Null(db.GetProject("p1")?.TimeArchived);

        db.UpsertProject("p2", "/repo2", name: "Second");
        Assert.Equal(["p1", "p2"], db.ListProjects(2).Select(p => p.Id).ToArray());
        Assert.Single(db.ListProjects(1));
    }

    [Fact]
    public void Inbox_AndEventSequence_ShareAggregateOrdering()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.UpsertProject("p1", ws.Root);
        db.UpsertSession(Sess("s1"));

        db.EnqueueInbox("i1", "s1", "User", "first", "steer", wakeOnRestart: true);
        db.EnqueueInbox("i2", "s1", "User", "second", "queue", enqueuedSeq: 10);
        db.EnqueueInbox("i1", "s1", "User", "duplicate", "steer"); // 幂等

        Assert.Equal(["first", "second"], db.QueryInboxPayloads("s1"));
        Assert.Equal(2, db.ListInbox("s1").Count);
        Assert.Equal(10, db.ListInbox("s1")[1].EnqueuedSeq);
        Assert.True(db.DeleteInbox("i1"));
        Assert.False(db.DeleteInbox("i1"));
        Assert.Equal(["second"], db.QueryInboxPayloads("s1"));

        // i1 消耗 1；i2 显式 enqueuedSeq=10；重复 i1 在 INSERT OR IGNORE 前消耗 2
        Assert.Equal(3, db.NextEventSeq("s1"));
        Assert.Equal(4, db.AppendEvent("s1", "type.a", "{}"));
        Assert.Equal(5, db.AppendEvent("s1", "type.b", "{}"));
        var rows = db.ReadEvents("s1", afterSeq: 4);
        Assert.Single(rows);
        Assert.Equal("type.b", rows[0].Type);
        Assert.Equal(5, rows[0].Seq);
        Assert.Empty(db.ReadEvents("other"));
    }

    [Fact]
    public void Job_Crud_AndDeleteBySession_CoversChildSession()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        var j1 = Job("n1", "s1");
        var j2 = Job("n2", "s2") with { ChildSessionId = "s1" };
        var j3 = Job("n3", "s3");
        db.UpsertJob(j1);
        db.UpsertJob(j2);
        db.UpsertJob(j3);

        Assert.Equal("running", db.GetJob("n1")?.Status);
        Assert.Null(db.GetJob("missing"));
        Assert.Equal(3, db.ListJobs().Count);

        db.UpsertJob(j1 with { Status = "done", Output = "ok" });
        Assert.Equal("done", db.GetJob("n1")?.Status);
        Assert.Equal("ok", db.GetJob("n1")?.Output);

        db.DeleteJobsBySession("s1"); // 命中 session_id 与 child_session_id
        Assert.Null(db.GetJob("n1"));
        Assert.Null(db.GetJob("n2"));
        Assert.NotNull(db.GetJob("n3"));

        db.DeleteJob("n3");
        Assert.Empty(db.ListJobs());
    }

    [Fact]
    public void InstructionState_Blob_AndEntries_RoundTrip()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.UpsertProject("p1", ws.Root);
        db.UpsertSession(Sess("s1"));

        db.SaveInstructionState("s1", 0, 5, "{}", "{\"a\":\"1\"}");
        db.SaveInstructionState("s1", 1, 9, "{}", "{\"a\":\"2\"}");
        var state = db.GetInstructionState("s1");
        Assert.NotNull(state);
        Assert.Equal(1, state!.EpochStart);
        Assert.Equal(9, state.ThroughSeq);
        Assert.Equal("{\"a\":\"2\"}", state.CurrentValues);

        db.PutInstructionBlob("h1", "be concise");
        db.PutInstructionBlob("h2", null);
        Assert.Equal("be concise", db.GetInstructionBlob("h1"));
        Assert.Null(db.GetInstructionBlob("h2"));

        db.UpsertInstructionEntry("s1", "AGENTS.md", "h1", false);
        db.UpsertInstructionEntry("s1", "OLD.md", "h2", true);
        db.UpsertInstructionEntry("s1", "AGENTS.md", "h1", true);
        var entries = db.ListInstructionEntries("s1");
        Assert.Equal(2, entries.Count);
        Assert.True(entries.Single(e => e.Key == "AGENTS.md").Removed);
        Assert.True(entries.Single(e => e.Key == "OLD.md").Removed);
    }

    [Fact]
    public void Message_AndPart_Ordering_AndDeleteMessages()
    {
        using var ws = new TempDir();
        using var db = Open(ws);
        db.UpsertProject("p1", ws.Root);
        db.UpsertSession(Sess("s1"));

        db.InsertMessage("m1", "s1", "user", 2, "{}");
        db.InsertMessage("m2", "s1", "assistant", 1, "{}");
        Assert.Equal(2, db.MessageCount("s1"));
        Assert.Equal(["m2", "m1"], db.ListMessages("s1").Select(m => m.Id).ToArray());

        db.InsertPart("m1", "s1", 1, "text", "{\"t\":\"b\"}", "call-2");
        db.InsertPart("m1", "s1", 0, "text", "{\"t\":\"a\"}", "call-1");
        var parts = db.ListParts("m1");
        Assert.Equal([0, 1], parts.Select(p => p.Ordinal).ToArray());
        Assert.Equal("call-1", parts[0].CallId);

        db.DeleteMessages("s1");
        Assert.Equal(0, db.MessageCount("s1"));
    }
}
