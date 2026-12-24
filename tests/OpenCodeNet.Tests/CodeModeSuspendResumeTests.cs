using System.Text.Json;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public class CodeModeSuspendResumeTests
{
    private sealed class Gate
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() => _tcs.TrySetResult();
        public Task WaitAsync(CancellationToken ct = default) => _tcs.Task.WaitAsync(ct);
        public Task WaitAsync(TimeSpan timeout) => _tcs.Task.WaitAsync(timeout);
    }

    private static CodeModeToolSpec Step(Func<int, int, CancellationToken, Task<object?>> execute, bool idempotent = true)
    {
        var schema = """{"type":"object","properties":{"i":{"type":"integer"}},"required":["i"]}""";
        return idempotent
            ? CodeModeToolSpec.Idempotent("step", "step", schema,
                (args, _, ct) => execute(int.Parse(args.GetProperty("i").GetRawText()), 0, ct))
            : new CodeModeToolSpec("step", "step", schema,
                (args, _, ct) => execute(int.Parse(args.GetProperty("i").GetRawText()), 0, ct));
    }

    private static CodeModeSnapshot SampleSnapshot(
        string? version = null, IReadOnlyList<string>? extensions = null,
        IReadOnlyDictionary<string, JsonElement>? durableStarted = null) =>
        new(version ?? CodeModeSnapshot.BuildFingerprint(), "run-1", "return 1;", "s1",
            extensions ?? ["builtin"], new CodeModeLimits(), 120, 1, 0,
            [new CodeModeAdmittedCall("step", "run-1:1")], [],
            durableStarted ?? new Dictionary<string, JsonElement>(),
            new Dictionary<string, JsonElement>(), new Dictionary<string, JsonElement>(),
            [], ["[log] hello"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    [Fact]
    public async Task SuspendResume_BasicResultLogsAndBudgetAcrossRuns()
    {
        var reached = new Gate();
        var release = new Gate();
        var count = 0;
        var before = new List<string>();
        var after = new List<string>();
        var hooks = new CodeModeHooks
        {
            BeforeTool = (ctx, _) => { lock (before) before.Add(ctx.Key); return Task.CompletedTask; },
            AfterTool = (ctx, call, _) => { lock (after) after.Add(ctx.Key + ":" + call.Status); return Task.CompletedTask; },
        };
        var spec = Step(async (i, _, ct) =>
        {
            var n = Interlocked.Increment(ref count);
            if (n == 2) { reached.Open(); await release.WaitAsync(ct); }
            return new Dictionary<string, object?> { ["i"] = i + 1 };
        });
        var limits = new CodeModeLimits(TimeoutMs: 10_000, MaxToolCalls: 3);
        var rt1 = new CodeModeRuntime([spec], limits, hooks, "s1", extensions: ["builtin"]);
        var program = rt1.Program("""
            console.log("begin");
            let i = 0;
            while (i < 3) { i = (await tools.step({ i })).i; }
            console.log("end");
            return i;
            """, "run-1");

        var running = program.RunAsync();
        await reached.WaitAsync(TimeSpan.FromSeconds(5));
        var suspended = await program.SuspendAsync(new CodeModeSuspendOptions(), TimeSpan.FromSeconds(5));
        Assert.True(suspended.Suspended, $"result={suspended.Result?.Ok} err={suspended.Result?.Error?.Kind}:{suspended.Result?.Error?.Message}");
        var state = suspended.State!;
        Assert.Equal("run-1", state.RunId);
        Assert.Equal(2, state.Calls.Count);
        Assert.Equal(2, state.CallSeq);
        Assert.Equal(2, state.Before.Count);
        Assert.Contains("[log] begin", state.Logs);
        Assert.True(state.ActiveTimeMs >= 0);
        Assert.Single(state.PendingIdempotent);
        Assert.Single(after); // 中断的第二次调用不触发 tool.after

        release.Open();
        var rt2 = new CodeModeRuntime([spec], limits, hooks, "s1", extensions: ["builtin"]);
        var resumed = await rt2.Resume(state).RunAsync();
        Assert.False(resumed.Suspended);
        Assert.True(resumed.Result!.Ok, resumed.Result.Error?.Message);
        Assert.Equal(3L, Convert.ToInt64(resumed.Result.Value));
        Assert.Equal(3, after.Count); // 挂起前 1 次 + 恢复后第 2、3 次调用各 1 次，中断不重复触发
        Assert.Contains("[log] end", resumed.Result.Logs!);
        Assert.Equal(3, before.Count); // before 不重复触发
        Assert.Equal(3, resumed.Result.ToolCalls!.Count);
        Assert.Equal(await running, suspended);
    }

    [Fact]
    public async Task SuspendWhilePlainToolRunning_RejectedAndRunContinues()
    {
        var entered = new Gate();
        var release = new Gate();
        var spec = new CodeModeToolSpec("slow", "slow", "{}",
            async (_, _, ct) => { entered.Open(); await release.WaitAsync(ct); return new Dictionary<string, object?> { ["ok"] = true }; });
        var runtime = new CodeModeRuntime([spec]);
        var program = runtime.Program("return await tools.slow({});");
        var running = program.RunAsync();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<CodeModeSuspendException>(
            () => program.SuspendAsync(waitForStart: TimeSpan.FromSeconds(1)));
        Assert.Equal(CodeModeSuspendErrorKind.WhileCallRunning, ex.Kind);

        release.Open();
        var outcome = await running;
        Assert.False(outcome.Suspended);
        Assert.True(outcome.Result!.Ok);
    }

    [Fact]
    public async Task Durable_StartBlocksSuspend_WaitInterruptedAndReconnectedOnResume()
    {
        var started = new Gate();
        var startRelease = new Gate();
        var waiting = new Gate();
        var jobResult = new Gate();
        var cancels = 0;
        var waitKeys = new List<string>();

        var phases = new CodeModeDurablePhases(
            Start: async (_, ctx, ct) =>
            {
                started.Open();
                await startRelease.WaitAsync(ct);
                return new Dictionary<string, object?> { ["job"] = ctx.Key, ["meta"] = "a" };
            },
            Wait: async (data, ctx, ct) =>
            {
                lock (waitKeys) waitKeys.Add(ctx.Key);
                waiting.Open();
                await jobResult.WaitAsync(ct);
                return new Dictionary<string, object?> { ["value"] = 42 };
            },
            Cancel: (_, _) => { Interlocked.Increment(ref cancels); return Task.CompletedTask; });
        var spec = CodeModeToolSpec.DurableTool("job", "job", "{}", phases);
        var rt1 = new CodeModeRuntime([spec], extensions: ["builtin"]);
        var program = rt1.Program("return (await tools.job({})).value;", "durable-1");
        var running = program.RunAsync();

        await started.WaitAsync(TimeSpan.FromSeconds(5));
        var blocked = await Assert.ThrowsAsync<CodeModeSuspendException>(
            () => program.SuspendAsync(waitForStart: TimeSpan.FromSeconds(1)));
        Assert.Equal(CodeModeSuspendErrorKind.WhileCallRunning, blocked.Kind);

        startRelease.Open();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var suspended = await program.SuspendAsync(new CodeModeSuspendOptions(), TimeSpan.FromSeconds(5));
        Assert.True(suspended.Suspended);
        var state = suspended.State!;
        Assert.Single(state.DurableStarted);
        Assert.Equal(0, cancels); // 挂起绝不调用 cancel

        var rt2 = new CodeModeRuntime([spec], extensions: ["builtin"]);
        var resumedTask = rt2.Resume(state).RunAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5)); // 恢复时立即重连 wait(data)
        Assert.Equal(2, waitKeys.Count);
        jobResult.Open();
        var final = await resumedTask;
        Assert.False(final.Suspended);
        Assert.True(final.Result!.Ok);
        Assert.Equal(42L, Convert.ToInt64(final.Result.Value));
        Assert.Empty(state.PendingIdempotent);
        Assert.Equal(0, cancels);
        await running;
    }

    [Fact]
    public async Task DurableCancel_OnlyOnRealCancellation()
    {
        var started = new Gate();
        var cancels = 0;
        var phases = new CodeModeDurablePhases(
            Start: (_, ctx, _) => { started.Open(); return Task.FromResult<object?>(new Dictionary<string, object?> { ["job"] = ctx.Key }); },
            Wait: (_, _, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith<object?>(_ => null, ct),
            Cancel: (_, _) => { Interlocked.Increment(ref cancels); return Task.CompletedTask; });
        var spec = CodeModeToolSpec.DurableTool("job", "job", "{}", phases);
        using var cts = new CancellationTokenSource();
        var running = new CodeModeRuntime([spec]).Program("return await tools.job({});").RunAsync(cts.Token);
        await started.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        var outcome = await running;
        Assert.False(outcome.Suspended);
        Assert.Equal(1, cancels);
    }

    [Fact]
    public async Task SnapshotTooLarge_FailsSuspendAndRunContinues()
    {
        var entered = new Gate();
        var release = new Gate();
        var spec = Step(async (i, _, ct) =>
        {
            entered.Open();
            if (i == 1) await release.WaitAsync(ct);
            return new Dictionary<string, object?> { ["i"] = i + 1 };
        });
        var runtime = new CodeModeRuntime([spec]);
        var program = runtime.Program("let a = await tools.step({ i: 1 }); return (await tools.step({ i: a.i })).i;");
        var running = program.RunAsync();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));

        var suspendTask = program.SuspendAsync(new CodeModeSuspendOptions(MaxBytes: 16), TimeSpan.FromSeconds(5));
        release.Open();
        var ex = await Assert.ThrowsAsync<CodeModeSuspendException>(() => suspendTask);
        Assert.Equal(CodeModeSuspendErrorKind.SnapshotTooLarge, ex.Kind);
        var outcome = await running;
        Assert.False(outcome.Suspended);
        Assert.True(outcome.Result!.Ok);
    }

    [Fact]
    public void ResumeRejects_VersionExtensionsAndToolMismatch()
    {
        var runtime = new CodeModeRuntime([], extensions: ["builtin"]);
        var ex1 = Assert.Throws<CodeModeSuspendException>(() => runtime.Resume(SampleSnapshot(version: "other")));
        Assert.Equal(CodeModeSuspendErrorKind.VersionMismatch, ex1.Kind);

        var ex2 = Assert.Throws<CodeModeSuspendException>(() => runtime.Resume(SampleSnapshot(extensions: ["missing"])));
        Assert.Equal(CodeModeSuspendErrorKind.ExtensionsMismatch, ex2.Kind);

        var started = new Dictionary<string, JsonElement> { ["run-1:1"] = JsonSerializer.SerializeToElement(new { job = "j" }) };
        var ex3 = Assert.Throws<CodeModeSuspendException>(() =>
            runtime.Resume(SampleSnapshot(durableStarted: started)));
        Assert.Equal(CodeModeSuspendErrorKind.ToolUnavailable, ex3.Kind);
    }

    [Fact]
    public void SnapshotStore_SaveLoadForkReleaseAndBlobs()
    {
        var path = Path.Combine(Path.GetTempPath(), "ocn-codemode-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var db = StructuredDatabase.Open(path);
            var store = new CodeModeSnapshotStore(db);
            var state = SampleSnapshot();
            Assert.True(store.IsEmpty("s1"));
            var hash = store.Save("s1", state, visibleSeq: 7);
            Assert.False(store.IsEmpty("s1"));
            Assert.True(store.IsEmpty("s2"));
            Assert.Equal(64, hash.Length);
            Assert.Equal(state.Version, store.Get("s1")!.Build);
            Assert.Equal(7, store.Get("s1")!.VisibleSeq);
            Assert.Equal(state.ToBytes(), store.LoadRoot("s1"));

            var loaded = store.Load("s1")!;
            Assert.Equal(state.RunId, loaded.RunId);
            Assert.Equal(state.Code, loaded.Code);
            Assert.Equal(state.ActiveTimeMs, loaded.ActiveTimeMs);
            Assert.Equal(state.Logs, loaded.Logs);

            var blob = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var blobHash = store.PutBlob(blob);
            Assert.Equal(blob, store.GetBlob(blobHash));
            Assert.Equal("66840dda154e8a113c31dd0ad32f7f3a366a80e8136979d8f5a101d3d29d6f72", blobHash);
            Assert.Null(store.GetBlob("0".PadRight(64, '0')));

            store.Fork("s1", "s2", throughSeq: 7);
            Assert.Equal(state.ToBytes(), store.LoadRoot("s2"));

            store.ReleaseFrom("s2", 8);
            Assert.False(store.IsEmpty("s2"));
            store.ReleaseFrom("s2", 7);
            Assert.True(store.IsEmpty("s2"));
            Assert.False(store.IsEmpty("s1"));

            store.Release("s1");
            Assert.True(store.IsEmpty("s1"));
            Assert.Empty(store.List());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    }

    [Fact]
    public async Task SuspendResume_IdempotentToolWrappingCancellation()
    {
        // 宿主工具（如 WebFetchTool）可能把挂起中断的 OperationCanceledException 包装成自身异常，
        // 运行时仍须识别为挂起中断而非工具失败，恢复后以同 key 重跑。
        var entered = new Gate();
        var release = new Gate();
        var after = new List<string>();
        var calls = 0;
        var schema = """{"type":"object","properties":{}}""";
        var spec = CodeModeToolSpec.Idempotent("slow", "slow", schema, async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.Open();
                try { await release.WaitAsync(ct); }
                catch (OperationCanceledException ex) { throw new InvalidOperationException("抓取失败: canceled", ex); }
            }
            return new Dictionary<string, object?> { ["ok"] = true };
        });
        var hooks = new CodeModeHooks
        {
            AfterTool = (ctx, call, _) => { lock (after) after.Add(ctx.Key + ":" + call.Status); return Task.CompletedTask; },
        };
        var runtime = new CodeModeRuntime([spec], hooks: hooks, extensions: ["builtin"]);
        var program = runtime.Program("return await tools.slow({});", "run-wrap");
        var running = program.RunAsync();
        await entered.WaitAsync(TimeSpan.FromSeconds(5));

        var suspended = await program.SuspendAsync(new CodeModeSuspendOptions(), TimeSpan.FromSeconds(5));
        Assert.True(suspended.Suspended, $"result={suspended.Result?.Ok} err={suspended.Result?.Error?.Message}");
        Assert.Single(suspended.State!.PendingIdempotent);
        Assert.Empty(after); // 中断调用不触发 tool.after

        release.Open();
        var resumed = await runtime.Resume(suspended.State).RunAsync();
        Assert.False(resumed.Suspended);
        Assert.True(resumed.Result!.Ok, resumed.Result.Error?.Message);
        Assert.Equal(2, calls);
        Assert.Single(after);
        Assert.Equal("run-wrap:1:completed", after[0]);
        Assert.Equal(await running, suspended);
    }
}
