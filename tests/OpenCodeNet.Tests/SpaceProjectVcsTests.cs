using System.Diagnostics;
using System.Text;
using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Projects;
using OpenCodeNet.Core.Spaces;
using OpenCodeNet.Core.Vcs;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class SpaceProjectVcsTests
{
    private static (StructuredDatabase Db, SpaceStore Spaces) CreateSpace(TempDir ws)
    {
        var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root), workspaceRoot: ws.Root);
        return (db, new SpaceStore(db));
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(10_000), "git timed out");
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    // ---------- SpaceStore ----------

    [Fact]
    public void Space_Write_AssignsSequentialRevisionsAndHeads()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            var (written, heads) = spaces.Write([
                new SpaceChange("prefs", "a", "1"),
                new SpaceChange("prefs", "b", "2"),
                new SpaceChange("chat", "x", "y"),
            ]);
            Assert.Equal(3, written.Count);
            Assert.Equal([1L, 2L, 1L], written.Select(w => w.Revision).ToArray());
            Assert.Equal(2, heads.Count);
            Assert.Equal("prefs", heads[0].Space);
            Assert.Equal(2, heads[0].Revision);
            Assert.Equal($"{spaces.Epoch}.2", heads[0].Cursor);
            Assert.Equal("chat", heads[1].Space);
            Assert.Equal(1, heads[1].Revision);
        }
    }

    [Fact]
    public void Space_Delete_TombstoneAndNoopOnUnsetKey()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            spaces.Write([new SpaceChange("s", "k", "v")]);
            var first = spaces.Write([new SpaceChange("s", "k", null)]);
            Assert.Single(first.Written);
            Assert.Null(first.Written[0].Value);
            Assert.Equal(2, first.Written[0].Revision);
            var again = spaces.Write([new SpaceChange("s", "k", null)]);
            Assert.Empty(again.Written);
            Assert.Equal(2, spaces.Head("s"));
        }
    }

    [Fact]
    public void Space_Sync_DeltaAndSnapshotWithEpoch()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            spaces.Write([new SpaceChange("s", "k1", "v1"), new SpaceChange("s", "k2", "v2")]);
            var page = Assert.Single(spaces.Sync([("s", null)]));
            Assert.Equal("snapshot", page.Type);
            Assert.Equal(2, page.Entries.Count);
            var cursor = page.Cursor;
            Assert.StartsWith(spaces.Epoch + ".", cursor);

            spaces.Write([new SpaceChange("s", "k2", "v2b"), new SpaceChange("s", "k3", null)]);
            var delta = Assert.Single(spaces.Sync([("s", cursor)]));
            Assert.Equal("delta", delta.Type);
            Assert.Equal("k2", Assert.Single(delta.Entries).Key);
            Assert.Equal("v2b", Assert.Single(delta.Entries).Value);
            Assert.Empty(delta.Deleted);

            var oldEpoch = spaces.Epoch;
            spaces.ResetEpoch();
            Assert.NotEqual(oldEpoch, spaces.Epoch);
            var afterReset = Assert.Single(spaces.Sync([("s", cursor)]));
            Assert.Equal("snapshot", afterReset.Type);
        }
    }

    [Fact]
    public void Space_AttachSubscribe_DeliversChangesInOrder()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            var events = new List<SpaceEvent>();
            spaces.Attach("stream_1", events.Add);
            Assert.True(spaces.Subscribe("stream_1", [("s", $"{spaces.Epoch}.0")]));
            spaces.Write([new SpaceChange("s", "a", "1"), new SpaceChange("s", "a", null)]);
            Assert.Equal(2, events.Count);
            Assert.Equal("experimental.space.updated", events[0].Type);
            Assert.Equal("experimental.space.deleted", events[1].Type);
            Assert.Equal(1, events[0].Revision);
            Assert.Equal(2, events[1].Revision);
            Assert.True(spaces.Unsubscribe("stream_1", ["s"]));
            spaces.Write([new SpaceChange("s", "b", "2")]);
            Assert.Equal(2, events.Count);
            Assert.False(spaces.Subscribe("missing", [("s", $"{spaces.Epoch}.0")]));
            spaces.Detach("stream_1");
        }
    }

    [Fact]
    public void Space_Write_EnforcesLimits()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            Assert.Throws<ArgumentException>(() => spaces.Write([]));
            Assert.Throws<ArgumentException>(() => spaces.Write(
                Enumerable.Range(0, SpaceStore.MaxChanges + 1)
                    .Select(i => new SpaceChange("s", "k" + i, "v")).ToArray()));
            Assert.Throws<ArgumentException>(() => spaces.Write([new SpaceChange("s", "k", new string('x', SpaceStore.MaxValueBytes + 1))]));
            Assert.Throws<ArgumentException>(() => spaces.Sync(Enumerable.Range(0, SpaceStore.MaxSpaces + 1)
                .Select(i => ("s" + i, (string?)null)).ToArray()));
        }
    }

    [Fact]
    public void Space_Purge_RaisesFloor()
    {
        using var ws = new TempDir();
        var (db, spaces) = CreateSpace(ws);
        using (db)
        {
            for (var i = 0; i < 5; i++) spaces.Write([new SpaceChange("s", "k" + i, "v" + i)]);
            for (var i = 0; i < 5; i++) spaces.Write([new SpaceChange("s", "k" + i, null)]);
            var before = spaces.Floor("s");
            Assert.Equal(0, before);
            spaces.Purge("s", limit: 2);
            Assert.True(spaces.Floor("s") > 0);
        }
    }

    // ---------- ProjectService ----------

    [Fact]
    public void Project_Ids_AreStable()
    {
        Assert.Equal(ProjectService.DirectoryId("/tmp/a"), ProjectService.DirectoryId("/tmp/a/"));
        Assert.NotEqual(ProjectService.DirectoryId("/tmp/a"), ProjectService.DirectoryId("/tmp/b"));
        Assert.Equal(ProjectService.RemoteId("https://github.com/Org/Repo.git"),
            ProjectService.RemoteId("git@github.com:Org/Repo.git"));
        Assert.Null(ProjectService.RemoteId("file:///local/repo"));
    }

    [Fact]
    public void Project_Resolve_And_List_ExcludesScratch()
    {
        using var ws = new TempDir();
        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root), workspaceRoot: ws.Root);
        var projects = new ProjectService(db, ws.Root);
        var plain = projects.Resolve(ws.Root);
        Assert.Equal(ProjectService.DirectoryId(ws.Root), plain.Id);
        Assert.Null(plain.Vcs);
        var listed = projects.List();
        Assert.Single(listed);
        Assert.Equal(plain.Id, listed[0].Id);

        var scratch = Path.Combine(ws.Root, "scratch", Guid.NewGuid().ToString());
        Directory.CreateDirectory(scratch);
        var scratchProject = projects.Resolve(scratch);
        Assert.StartsWith("scratch-", scratchProject.Id);
        Assert.Single(projects.List());
    }

    [Fact]
    public void Project_Update_Activate_And_Sweep()
    {
        using var ws = new TempDir();
        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root), workspaceRoot: ws.Root);
        var projects = new ProjectService(db, ws.Root);
        var resolved = projects.Resolve(ws.Root);
        var info = projects.Update(new ProjectUpdateInput(resolved.Id, Name: "Demo", StartCommand: "dotnet run"));
        Assert.NotNull(info);
        Assert.Equal("Demo", info.Name);
        Assert.Contains("dotnet run", info.Commands!);

        projects.Activate(resolved.Id);
        var row = db.GetProject(resolved.Id)!;
        Assert.True(row.TimeActive > 0);
        var updatedBefore = row.TimeUpdated;
        projects.Activate(resolved.Id);
        Assert.Equal(updatedBefore, db.GetProject(resolved.Id)!.TimeUpdated);

        // 人为把项目改为陈旧的归档候选，并移除目录。
        var ghost = Path.Combine(ws.Root, "ghost");
        Directory.CreateDirectory(ghost);
        var ghostResolved = projects.Resolve(ghost, persist: false);
        db.UpsertProject(ghostResolved.Id, ghost, "ghost", null, null, null, "[]", null, null);
        db.Run("UPDATE project SET time_active=0, time_updated=0 WHERE id=$id", ("$id", ghostResolved.Id));
        Directory.Delete(ghost);
        projects.Sweep();
        Assert.NotNull(db.GetProject(ghostResolved.Id)!.TimeArchived);
        Assert.DoesNotContain(projects.List(), p => p.Id == ghostResolved.Id);
        Assert.Equal(2, projects.List(archived: true).Count);
    }

    // ---------- VcsPatch ----------

    [Fact]
    public void VcsPatch_AddDeleteEmpty_AndCount()
    {
        var add = VcsPatch.AddPatch("a.txt", "one\ntwo\n");
        Assert.Contains("--- a.txt", add);
        Assert.Contains("+++ a.txt", add);
        Assert.Contains("@@ -0,0 +1,2 @@", add);
        Assert.Contains("+one\n+two\n", add);
        Assert.Equal(new PatchCounts(2, 0), VcsPatch.CountPatch(add));

        var del = VcsPatch.DeletePatch("a.txt", "one\ntwo\n");
        Assert.Contains("@@ -1,2 +0,0 @@", del);
        Assert.Equal(new PatchCounts(0, 2), VcsPatch.CountPatch(del));

        var empty = VcsPatch.EmptyPatch("a.txt");
        Assert.Contains("--- a.txt", empty);
        Assert.Contains("+++ a.txt", empty);
        Assert.Equal(new PatchCounts(0, 0), VcsPatch.CountPatch(empty));
    }

    [Fact]
    public void VcsPatch_Replace_GeneratesSingleHunk()
    {
        var patch = VcsPatch.FormatPatch("f.txt", "a\nb\nc\n", "a\nB\nc\n");
        Assert.Contains("@@ -2,1 +2,1 @@", patch);
        Assert.Contains("-b\n+B\n", patch);
        Assert.Equal(new PatchCounts(1, 1), VcsPatch.CountPatch(patch));
    }

    [Fact]
    public void VcsPatch_SplitGitPatch_AndChunksByFile()
    {
        var git = "diff --git a/x.txt b/x.txt\n--- a/x.txt\n+++ b/x.txt\n@@ -1 +1 @@\n-a\n+b\n" +
                  "diff --git a/dir/中文.txt b/dir/中文.txt\n--- a/dir/中文.txt\n+++ b/dir/中文.txt\n@@ -0,0 +1 @@\n+你好\n";
        var chunks = VcsPatch.SplitGitPatch(new Patch(git, false));
        Assert.Equal(2, chunks.Count);
        var byFile = VcsPatch.ChunksByFile(new Patch(git, false), _ => null);
        Assert.Equal(2, byFile.Count);
        Assert.Contains("+b", byFile["x.txt"]);
        Assert.Contains("+你好", byFile["dir/中文.txt"]);

        var truncated = VcsPatch.SplitGitPatch(new Patch(git + "diff --git a/partial b/partial\n", true));
        Assert.Equal(2, truncated.Count);

        var quoted = "diff --git \"a/has space.txt\" \"b/has space.txt\"\n--- \"a/has space.txt\"\n+++ \"b/has space.txt\"\n@@ -0,0 +1 @@\n+hi\n";
        Assert.Contains("has space.txt", VcsPatch.ChunksByFile(new Patch(quoted, false), _ => null).Keys);
    }

    // ---------- VcsService ----------

    [Fact]
    public void Vcs_Service_InfoBranchesStatusDiff()
    {
        using var ws = new TempDir();
        Git(ws.Root, "init", "-b", "main");
        Git(ws.Root, "config", "user.name", "Test");
        Git(ws.Root, "config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "line1\n");
        Git(ws.Root, "add", ".");
        Git(ws.Root, "commit", "-m", "init");

        var vcs = new VcsService(ws.Root);
        Assert.Equal("git", vcs.Info().Provider);
        Assert.Equal("main", vcs.Info().Branch.Current);
        Assert.Contains("main", vcs.Branches());
        Assert.Empty(vcs.Status());

        File.WriteAllText(Path.Combine(ws.Root, "a.txt"), "line1\nline2\n");
        File.WriteAllText(Path.Combine(ws.Root, "untracked.txt"), "new\n");
        var status = vcs.Status();
        Assert.Contains(status, s => s.File == "a.txt" && s.Status == "modified" && s.Additions == 1);
        Assert.Contains(status, s => s.File == "untracked.txt" && s.Status == "added");

        var working = vcs.Diff("working");
        Assert.Contains(working, d => d.File == "a.txt" && d.Additions == 1);
        Assert.Contains(working, d => d.File == "untracked.txt" && d.Additions == 1);
    }

    [Fact]
    public void Vcs_Initialize_CreatesGitRepoAndRejectsConflict()
    {
        using var ws = new TempDir();
        var vcs = new VcsService(ws.Root);
        Assert.Null(VcsService.Detect(ws.Root));
        vcs.Initialize("git");
        Assert.Equal("git", VcsService.Detect(ws.Root));
        var ex = Assert.Throws<VcsInitializeException>(() => vcs.Initialize("git"));
        Assert.Equal("conflict", ex.Kind);
        var unknown = Assert.Throws<VcsInitializeException>(() => vcs.Initialize("svn"));
        Assert.Equal("unknown", unknown.Kind);
    }

    [Fact]
    public async Task SpaceProjectVcsCommand_SpaceAndVcs_Work()
    {
        using var ws = new TempDir();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(0, await SpaceProjectVcsCommand.ExecuteAsync("space",
            ["write", "prefs", "theme", "dark"], ws.Root, stdout, stderr));
        Assert.Contains("\"revision\":1", stdout.ToString());

        stdout = new StringWriter();
        Assert.Equal(0, await SpaceProjectVcsCommand.ExecuteAsync("space",
            ["sync", "prefs"], ws.Root, stdout, stderr));
        Assert.Contains("dark", stdout.ToString());

        stdout = new StringWriter();
        Assert.Equal(0, await SpaceProjectVcsCommand.ExecuteAsync("project",
            ["list"], ws.Root, stdout, stderr));
        Assert.Equal("[]", stdout.ToString().Trim());

        stdout = new StringWriter();
        Assert.Equal(0, await SpaceProjectVcsCommand.ExecuteAsync("vcs",
            ["init"], ws.Root, stdout, stderr));
        Assert.Equal("git", VcsService.Detect(ws.Root));
    }
}
