using System.Collections.Concurrent;
using OpenCodeNet.Core.Loop;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 SessionRunCoordinator 的幂等准入、resume=false、Restore 去重与取消边界。</summary>
public sealed class SessionRunCoordinatorBoundaryTests
{
    [Fact]
    public async Task Admit_IdempotentFirstAdmissionWins()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var texts = new ConcurrentQueue<string>();
        var coordinator = new SessionRunCoordinator(async (r, _) =>
        {
            texts.Enqueue(r.Text);
            started.TrySetResult();
            await release.Task;
        });

        var first = await coordinator.AdmitAsync("s1", "first", id: "dup");
        await started.Task;
        var second = await coordinator.AdmitAsync("s1", "second", id: "dup");
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(0, coordinator.PendingCount("s1")); // 重复 ID 未入队

        release.TrySetResult();
        await coordinator.WaitAsync("s1");
        Assert.Equal(["first"], texts.ToArray());
    }

    [Fact]
    public async Task Admit_ResumeFalse_RecordsWithoutDispatch()
    {
        var calls = 0;
        var coordinator = new SessionRunCoordinator((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });

        var request = await coordinator.AdmitAsync("s1", "later", id: "p1",
            delivery: RunDelivery.Queue, resume: false);
        Assert.False(request.Resume);
        Assert.Equal(1, coordinator.PendingCount("s1"));
        await Task.Delay(30);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Restore_DeduplicatesById_AndPreservesOrder()
    {
        var texts = new ConcurrentQueue<string>();
        var coordinator = new SessionRunCoordinator((r, _) =>
        {
            texts.Enqueue(r.Text);
            return Task.CompletedTask;
        });

        var r1 = new RunRequest("r1", "s1", "one", RunDelivery.Input);
        await coordinator.RestoreAsync([
            r1,
            r1,
            new RunRequest("r2", "s1", "two", RunDelivery.Input),
        ]);
        await coordinator.WaitAsync("s1");

        Assert.Equal(["one", "two"], texts.ToArray());
    }

    [Fact]
    public async Task Cancel_InterruptsRunningHandler()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new SessionRunCoordinator(async (_, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
        });

        await coordinator.SubmitAsync("s1", "A");
        await started.Task;
        await coordinator.CancelAsync("s1");
        await coordinator.WaitAsync("s1");
        await canceled.Task;
    }

    [Fact]
    public async Task WaitAsync_UnknownSession_AndDistinctOwnerIds()
    {
        var a = new SessionRunCoordinator((_, _) => Task.CompletedTask);
        var b = new SessionRunCoordinator((_, _) => Task.CompletedTask);
        Assert.NotEqual(a.OwnerId, b.OwnerId);
        Assert.Equal(a.OwnerId, a.OwnerId);
        await a.WaitAsync("none");
        Assert.Equal(0, a.PendingCount("none"));
        Assert.False(a.HasSteer("none"));
        Assert.Null(a.TakeSteer("none"));
    }
}
