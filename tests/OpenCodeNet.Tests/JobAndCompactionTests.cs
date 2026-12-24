using System.Text.Json;
using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Jobs;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class JobAndCompactionTests
{
    private sealed class JobHarness : IDisposable
    {
        public required StructuredDatabase Db { get; init; }
        public required JobService Jobs { get; init; }
        public required List<JobInfo> Updates { get; init; }
        public void Deconstruct(out StructuredDatabase db, out JobService jobs, out List<JobInfo> updates)
        {
            db = Db;
            jobs = Jobs;
            updates = Updates;
        }
        public void Dispose()
        {
            Jobs.Dispose();
            Db.Dispose();
        }
    }

    private static JobHarness Create(TempDir ws)
    {
        var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        var updates = new List<JobInfo>();
        var jobs = new JobService(db, info => updates.Add(info));
        return new JobHarness { Db = db, Jobs = jobs, Updates = updates };
    }

    private static JobRecovery Shell(string sessionId, string shellId = "sh_1") =>
        new(JobKind.Shell, SessionID: sessionId, ShellID: shellId, Command: "echo hello");

    [Fact]
    public async Task Start_Wait_And_PersistCompletion()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, updates) = h;
        var info = jobs.Start(new JobStartInput("job_1", "shell", "Echo",
            Recovery: Shell("s1"), Background: true, Run: _ => Task.FromResult("hello")));
        Assert.Equal(JobStatus.Running, info.Status);
        Assert.NotNull(info.NotificationID);
        Assert.Single(db.ListJobs());

        var wait = await jobs.WaitAsync("job_1", 5000);
        Assert.False(wait.TimedOut);
        Assert.Equal(JobStatus.Completed, wait.Info?.Status);
        Assert.Equal("hello", wait.Info?.Output);

        var row = db.GetJob(info.NotificationID!);
        Assert.NotNull(row);
        Assert.Equal(JobStatus.Completed, row.Status);
        Assert.Equal("hello", row.Output);
        var listed = Assert.Single(jobs.BackgroundJobs(), j => j.Id == "job_1");
        Assert.Equal("Echo", listed.Title);
        Assert.Equal(JobKind.Shell, listed.Kind);
        Assert.NotNull(listed.Time.Completed);
        Assert.Contains(updates, u => u.Id == "job_1" && u.Status == JobStatus.Completed);
    }

    [Fact]
    public async Task Start_SameIdRunning_ReusesExisting()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = jobs.Start(new JobStartInput("job_dup", "shell", Recovery: Shell("s1"),
            Background: true, Run: _ => gate.Task));
        var second = jobs.Start(new JobStartInput("job_dup", "shell", "Different",
            Recovery: Shell("s1"), Background: true, Run: _ => Task.FromResult("other")));
        Assert.Equal(first.NotificationID, second.NotificationID);
        Assert.Null(second.Title);
        gate.SetResult("done");
        var wait = await jobs.WaitAsync("job_dup", 5000);
        Assert.Equal("done", wait.Info?.Output);
    }

    [Fact]
    public void Progress_PublishesUpdatedOnlyWhenChanged()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (_, jobs, updates) = h;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Start(new JobStartInput("job_p", "shell", Recovery: Shell("s1"),
            Background: true, Run: _ => gate.Task));
        var p = new JobProgress(0.5, 1.0, "half", "rendering");
        var updated = jobs.Progress("job_p", p);
        Assert.NotNull(updated);
        Assert.Equal(0.5, updated.Progress?.Progress);
        Assert.Equal(2, updates.Count); // start + progress
        Assert.Null(jobs.Progress("job_p", p with { })); // 相等不重复发布
        Assert.Equal(2, updates.Count);
        gate.SetResult("ok");
    }

    [Fact]
    public async Task Block_RaceWithBackground_ReturnsBackgrounded()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Start(new JobStartInput("job_b", "shell", Recovery: Shell("s1"),
            Background: true, Run: _ => gate.Task));
        var blockTask = jobs.BlockAsync("job_b", "s1");
        await Task.Delay(30);
        jobs.Background("job_b");
        var outcome = await blockTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(outcome);
        Assert.Equal("backgrounded", outcome.Type);
        Assert.Equal(JobStatus.Running, outcome.Info.Status);
        gate.SetResult("late");
        await jobs.WaitAsync("job_b", 5000);
    }

    [Fact]
    public async Task Block_WhenJobFinishes_ReturnsFinished()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Start(new JobStartInput("job_bf", "shell", Recovery: Shell("s1"), Run: _ => gate.Task));
        var blockTask = jobs.BlockAsync("job_bf", "s1");
        await Task.Delay(20);
        gate.SetResult("finished");
        var outcome = await blockTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(outcome);
        Assert.Equal("finished", outcome.Type);
        Assert.Equal(JobStatus.Completed, outcome.Info.Status);
    }

    [Fact]
    public async Task Cancel_CallerPersistsCancelled_QuietDeletesRow()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        var gate = new CancellationTokenSource();
        jobs.Start(new JobStartInput("job_c", "shell", Recovery: Shell("s1"), Background: true,
            Run: async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }));
        var nid = jobs.Get("job_c")!.NotificationID!;
        var cancelled = jobs.Cancel("job_c");
        Assert.Equal(JobStatus.Cancelled, cancelled?.Status);
        Assert.True(jobs.IsCancelled("job_c"));
        Assert.Equal(JobStatus.Cancelled, db.GetJob(nid)?.Status);

        jobs.Start(new JobStartInput("job_q", "shell", Recovery: Shell("s1"), Background: true,
            Run: async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }));
        var qnid = jobs.Get("job_q")!.NotificationID!;
        jobs.Cancel("job_q", quiet: true);
        Assert.Null(db.GetJob(qnid));
        Assert.DoesNotContain(jobs.BackgroundJobs(), j => j.Id == "job_q");
        await Task.CompletedTask;
    }

    [Fact]
    public void CancelSession_ClearsRowsAndEntries()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        foreach (var id in new[] { "a", "b" })
            jobs.Start(new JobStartInput(id, "shell", Recovery: Shell("s1"), Background: true,
                Run: async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }));
        jobs.Start(new JobStartInput("other", "shell", Recovery: Shell("s2"), Background: true,
            Run: async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }));
        Assert.Equal(3, db.ListJobs().Count);
        var cancelled = jobs.CancelSession("s1");
        Assert.Equal(2, cancelled.Count);
        Assert.Single(db.ListJobs());
        Assert.Single(jobs.BackgroundJobs(), j => j.SessionID == "s2");
    }

    [Fact]
    public async Task Hold_BlocksSettleUntilUnhold()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        jobs.Start(new JobStartInput("job_h", "shell", Recovery: Shell("s1"),
            Background: true, Held: true, Run: _ => Task.FromResult("ok")));
        await Task.Delay(60);
        Assert.Equal(JobStatus.Running, jobs.Get("job_h")?.Status);
        jobs.Unhold("job_h");
        var wait = await jobs.WaitAsync("job_h", 5000);
        Assert.Equal(JobStatus.Completed, wait.Info?.Status);
    }

    [Fact]
    public void Rehydrate_RestoresStartedAtFromRowWithoutRewrite()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        var recovery = Shell("s1");
        db.UpsertJob(new JobRecord("msg_rehydrate", "job_r", "s1", null, JobKind.Shell, "Echo",
            JobStatus.Running, null, null, recovery.ToJson(), 123456789, 123456789));
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = jobs.Rehydrate(new JobStartInput("job_r", "shell", "Echo",
            Recovery: recovery, NotificationID: "msg_rehydrate", Background: true, Run: _ => gate.Task));
        Assert.Equal(123456789, info.StartedAt);
        Assert.Equal("msg_rehydrate", info.NotificationID);
        Assert.Single(db.ListJobs());
        gate.SetResult("ok");
    }

    [Fact]
    public async Task CompleteBackground_DeletesRowAndReleasesAcknowledged()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = jobs.Start(new JobStartInput("job_cb", "shell", Recovery: Shell("s1"),
            Background: true, Run: _ => gate.Task));
        jobs.CompleteBackground(info.NotificationID!);
        Assert.Empty(db.ListJobs());
        Assert.DoesNotContain(jobs.UnacknowledgedBackground(), u => u.Id == "job_cb");
        gate.SetResult("done");
        var wait = await jobs.WaitAsync("job_cb", 5000);
        Assert.Equal(JobStatus.Completed, wait.Info?.Status);
        Assert.Empty(db.ListJobs()); // consumed 后结算不得复活库行
    }

    [Fact]
    public void PrepareSubagentReport_OncePerGenerationAndRecordSubagentReport()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new JobRecovery(JobKind.Subagent, ChildSessionID: "child_1",
            ParentSessionID: "parent_1", Agent: "general", Description: "Do work");
        jobs.Start(new JobStartInput("child_1", "subagent", Recovery: recovery,
            Background: true, Run: _ => gate.Task));
        var reported = jobs.PrepareSubagentReport("child_1");
        Assert.NotNull(reported);
        Assert.Null(jobs.PrepareSubagentReport("child_1"));
        jobs.RecordSubagentReport(new JobSubagentReport(reported.Value.NotificationID, recovery,
            JobStatus.Completed, Output: "summary", StartedAt: reported.Value.StartedAt));
        var row = db.GetJob(reported.Value.NotificationID);
        Assert.NotNull(row);
        Assert.Equal(JobStatus.Completed, row.Status);
        Assert.Equal("summary", row.Output);
        Assert.Equal("child_1", row.ChildSessionId);
        gate.SetResult("summary");
    }

    [Fact]
    public async Task Hold_AfterSeq_PersistedInSubagentRecovery()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var (db, jobs, _) = h;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = new JobRecovery(JobKind.Subagent, ChildSessionID: "child_2",
            ParentSessionID: "parent_1", Agent: "general", Description: "Work");
        jobs.Start(new JobStartInput("child_2", "subagent", Recovery: recovery,
            Background: true, Run: _ => gate.Task));
        jobs.Hold("child_2", 42);
        Assert.Equal(42, jobs.SubagentAfterSeq("child_2"));
        var nid = jobs.Get("child_2")!.NotificationID!;
        Assert.Equal(42, JobRecovery.Parse(db.GetJob(nid)!.Recovery)?.AfterSeq);
        jobs.Unhold("child_2");
        gate.SetResult("ok");
        await jobs.WaitAsync("child_2", 5000);
    }

    [Fact]
    public void List_And_Outstanding_WithDescendants()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        var gate = new CancellationTokenSource();
        Func<CancellationToken, Task<string>> forever = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        };
        jobs.Start(new JobStartInput("j_root", "shell", Recovery: Shell("root"), Background: true, Run: forever));
        jobs.Start(new JobStartInput("j_child", "shell", Recovery: Shell("child"), Background: true, Run: forever));
        var lookup = new FuncJobSessionLookup(id => id == "child" ? ("root", null, null) : null);
        Assert.Single(jobs.List("root", descendants: false, lookup: lookup));
        Assert.Equal(2, jobs.List("root", descendants: true, lookup: lookup).Count);
        Assert.Equal(2, jobs.List(kind: JobKind.Shell, status: JobStatus.Running).Count);
        Assert.Equal(2, jobs.Outstanding(lookup, "root").Count);
        Assert.Single(jobs.Outstanding(lookup, "child"));
        jobs.CancelSession("root");
    }

    [Fact]
    public async Task CompactionJobRunner_EnqueueWaitAndCollectBackgroundWork()
    {
        using var ws = new TempDir();
        using var h = Create(ws);
        var jobs = h.Jobs;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Start(new JobStartInput("bg_shell", "shell", Recovery: Shell("s1"),
            Background: true, Run: _ => gate.Task));
        var runner = new CompactionJobRunner(jobs);
        var info = runner.Enqueue("s1", _ => Task.FromResult("summary"));
        Assert.Equal("compaction:s1", info.Id);
        var wait = await runner.WaitAsync("s1", 5000);
        Assert.Equal(JobStatus.Completed, wait.Info?.Status);
        var collected = runner.CollectBackgroundWork("s1");
        Assert.Single(collected);
        var formatted = CompactionBackgroundWork.Format(collected);
        Assert.Contains("<background-work>", formatted);
        Assert.Contains("- shell (sh_1): echo hello", formatted);
        Assert.Contains(CompactionBackgroundWork.Note, $"{formatted}\n{CompactionBackgroundWork.Note}");
        gate.SetResult("done");
        await jobs.WaitAsync("bg_shell", 5000);
    }

    [Fact]
    public void CompactionBackgroundWork_TruncatesAndLimits()
    {
        var longCmd = new string('x', 500);
        var truncated = CompactionBackgroundWork.Truncate(longCmd, CompactionBackgroundWork.MaxCommandChars);
        Assert.Equal(CompactionBackgroundWork.MaxCommandChars, truncated.Length);
        Assert.EndsWith("…", truncated);
        Assert.Equal("a b c", CompactionBackgroundWork.Clean("  a\n b\t c  "));

        var items = Enumerable.Range(0, 30).Select(i => new JobRecovery(JobKind.Image,
            SessionID: "s1", Path: $"p{i}.png", Model: "m")).ToArray();
        Assert.Equal("", CompactionBackgroundWork.Format(Array.Empty<JobRecovery>()));
        var text = CompactionBackgroundWork.Format(items);
        Assert.Equal(30, text.Split('\n').Length - 2);
    }

    [Fact]
    public void JobRecovery_ParseAndSerialize_RoundTrip()
    {
        var recovery = new JobRecovery(JobKind.Subagent, ChildSessionID: "c", ParentSessionID: "p",
            Agent: "general", Description: "desc", AfterSeq: 7,
            Outstanding: [new JobRecovery(JobKind.CodeMode, SessionID: "p", JobID: "j1")]);
        var parsed = JobRecovery.Parse(recovery.ToJson());
        Assert.NotNull(parsed);
        Assert.Equal(JobKind.Subagent, parsed.Kind);
        Assert.Equal(7, parsed.AfterSeq);
        Assert.Single(parsed.Outstanding!);
        Assert.Equal(JobKind.CodeMode, parsed.Outstanding![0].Kind);
        Assert.Null(JobRecovery.Parse("""{"kind":"unknown"}"""));
    }

    [Fact]
    public async Task JobCommand_ListAndCancel_Works()
    {
        using var ws = new TempDir();
        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        var recovery = Shell("s1");
        db.UpsertJob(new JobRecord("msg_cli", "cli_job", "s1", null, JobKind.Shell, "Echo",
            JobStatus.Running, null, null, recovery.ToJson(), 100, 100));
        db.Dispose();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(0, await JobCommand.ExecuteAsync(["list", "--json"], ws.Root, stdout, stderr));
        using var doc = JsonDocument.Parse(stdout.ToString().Trim());
        Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal("cli_job", doc.RootElement[0].GetProperty("id").GetString());
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await JobCommand.ExecuteAsync(["cancel", "cli_job"], ws.Root, stdout, stderr));
        Assert.Contains("cancelled", stdout.ToString());
    }
}
