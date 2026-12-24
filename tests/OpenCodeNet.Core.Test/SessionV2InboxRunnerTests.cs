using System.Collections.Concurrent;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

/// <summary>对齐 specs/v2/session.md 的 inbox / runner 语义测试。</summary>
public sealed class SessionV2InboxRunnerTests
{
    [Fact]
    public void Inbox_Admit_IsIdempotentAndResumeOnlySchedules()
    {
        using var ws = new TempDir();
        var inbox = new SessionInbox(ws.Root);

        var first = inbox.Admit("s1", "hello", itemId: "i1");
        Assert.False(first.Duplicate);
        Assert.True(first.ShouldWake);
        Assert.Equal(InboxDelivery.Steer, first.Item.Delivery);

        var retry = inbox.Admit("s1", "different payload", itemId: "i1");
        Assert.True(retry.Duplicate);
        Assert.False(retry.ShouldWake);
        Assert.Equal("hello", retry.Item.Text); // 首次准入生效

        var noResume = inbox.Admit("s1", "silent", itemId: "i2", resume: false);
        Assert.False(noResume.Duplicate);
        Assert.False(noResume.ShouldWake); // resume=false 只记录，不调度
        Assert.Equal(2, inbox.Load("s1").Count);

        Assert.Throws<InvalidOperationException>(() =>
            inbox.Admit("s2", "cross-session", itemId: "i1"));
        Assert.Throws<InvalidOperationException>(() =>
            inbox.Admit("s1", "cross-type", itemId: "i1", type: InboxItemType.Synthetic));
    }

    [Fact]
    public void Inbox_Delivery_SteerPriorityQueueIdleAndControlBoundary()
    {
        using var ws = new TempDir();
        var inbox = new SessionInbox(ws.Root);

        inbox.Admit("s1", "Q1", delivery: InboxDelivery.Queue);
        inbox.Admit("s1", "S1", delivery: InboxDelivery.Steer);
        inbox.Admit("s1", "Q2", delivery: InboxDelivery.Queue);

        Assert.Equal("S1", inbox.DeliverAtBoundary("s1", idle: false)?.Text); // steer 优先
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: false));              // queue 仅在 idle 交付
        Assert.Equal("Q1", inbox.DeliverAtBoundary("s1", idle: true)?.Text);  // idle 边界一条

        inbox.Admit("s1", "S2", delivery: InboxDelivery.Steer);
        Assert.Equal("S2", inbox.DeliverAtBoundary("s1", idle: false)?.Text); // 交付期间到达的 steer 仍优先
        Assert.Equal("Q2", inbox.DeliverAtBoundary("s1", idle: true)?.Text);
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: true));

        // control item 形成交付边界：后续 steer 不能跨越
        inbox.Admit("s1", "compact", type: InboxItemType.Compaction);
        inbox.Admit("s1", "S3", delivery: InboxDelivery.Steer);
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: false));
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: true));
        Assert.Equal("compact", inbox.TakeControl("s1")?.Text);
        Assert.Equal("S3", inbox.DeliverAtBoundary("s1", idle: false)?.Text);
    }

    [Fact]
    public void Inbox_MarkDeliveredAndCancelPending_AreIdempotent()
    {
        using var ws = new TempDir();
        var inbox = new SessionInbox(ws.Root);
        inbox.Admit("s1", "A", itemId: "a");
        inbox.Admit("s1", "B", itemId: "b");

        var delivered = inbox.MarkDelivered("s1", "a");
        Assert.NotNull(delivered);
        Assert.Equal("delivered", delivered!.Status);
        Assert.NotNull(delivered.DeliveredAt);
        Assert.Null(inbox.MarkDelivered("s1", "a")); // 幂等

        Assert.Equal(1, inbox.CancelPending("s1"));
        Assert.Empty(inbox.Pending("s1"));
        Assert.Equal(2, inbox.Load("s1").Count); // 保留历史项，不物理删除
    }

    [Fact]
    public void InstructionAssembler_Sync_ProducesContentAddressedDeltas()
    {
        using var ws = new TempDir();
        ws.Write("AGENTS.md", "be concise");
        ws.Write(".opencode/instructions/style.md", "use C# 14");
        var assembler = new InstructionAssembler(ws.Root);

        var initial = assembler.Sync();
        Assert.Equal(3, initial.Count); // builtin + AGENTS.md + style.md
        Assert.All(initial, d =>
        {
            Assert.NotNull(d.Hash);
            Assert.Equal(64, d.Hash!.Length);
            Assert.Equal(d.Hash, InstructionAssembler.Hash(d.Text!));
        });
        Assert.Empty(assembler.Sync()); // 无变化则无 delta

        ws.Write("AGENTS.md", "be very concise");
        var changed = assembler.Sync();
        Assert.Single(changed);
        Assert.Equal("AGENTS.md", changed[0].Key);
        Assert.NotEqual(initial.First(d => d.Key == "AGENTS.md").Hash, changed[0].Hash);

        File.Delete(Path.Combine(ws.Root, ".opencode", "instructions", "style.md"));
        var removed = assembler.Sync();
        Assert.Single(removed);
        Assert.Equal("removed", removed[0].Hash);

        var baseline = assembler.RenderBaseline();
        Assert.Contains("be very concise", baseline);
        Assert.Equal(baseline, assembler.RenderBaseline()); // 稳定可复现
    }

    [Fact]
    public async Task Coordinator_Admit_IdempotentAndResumeFalseDoesNotSchedule()
    {
        var order = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var coordinator = new SessionRunCoordinator(async (request, _) =>
        {
            order.Enqueue(request.Text);
            if (first)
            {
                first = false;
                started.TrySetResult();
                await release.Task;
            }
        });

        var a = await coordinator.AdmitAsync("s1", "A", id: "i1");
        await started.Task;
        var retry = await coordinator.AdmitAsync("s1", "A-dup", id: "i1");
        Assert.Equal(a.Id, retry.Id);
        var silent = await coordinator.AdmitAsync("s1", "silent", id: "i2", resume: false);
        Assert.Equal("i2", silent.Id);
        Assert.Equal(1, coordinator.PendingCount("s1")); // A 已领取执行，silent 仍在 inbox

        release.TrySetResult();
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A" }, order.ToArray());
        Assert.Equal(1, coordinator.PendingCount("s1")); // resume=false 项保留，未被调度
    }

    [Fact]
    public async Task Coordinator_Admit_MultipleSteersKeepEnqueueOrder()
    {
        var order = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var coordinator = new SessionRunCoordinator(async (request, _) =>
        {
            order.Enqueue(request.Text);
            if (first)
            {
                first = false;
                started.TrySetResult();
                await release.Task;
            }
        });

        await coordinator.AdmitAsync("s1", "A", delivery: RunDelivery.Input);
        await started.Task;
        await coordinator.AdmitAsync("s1", "S1", delivery: RunDelivery.Steer);
        await coordinator.AdmitAsync("s1", "S2", delivery: RunDelivery.Steer);
        release.TrySetResult();
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A", "S1", "S2" }, order.ToArray());
    }

    [Fact]
    public async Task Coordinator_Queue_DeliversOneAtIdleBoundaryAndSteerWins()
    {
        var order = new ConcurrentQueue<string>();
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = 0;
        var coordinator = new SessionRunCoordinator(async (request, _) =>
        {
            order.Enqueue(request.Text);
            var s = Interlocked.Increment(ref stage);
            if (s == 1)
            {
                aStarted.TrySetResult();
                await aRelease.Task;
            }
            else if (s == 2)
            {
                q1Started.TrySetResult();
                await q1Release.Task;
            }
        });

        await coordinator.AdmitAsync("s1", "A", delivery: RunDelivery.Input);
        await aStarted.Task;
        await coordinator.AdmitAsync("s1", "Q1", delivery: RunDelivery.Queue);
        await coordinator.AdmitAsync("s1", "Q2", delivery: RunDelivery.Queue);

        aRelease.TrySetResult();
        await q1Started.Task; // A 结束后 idle 边界先交付一条 queue：Q1

        Assert.Equal(1, coordinator.PendingCount("s1")); // Q2 保持 pending
        await coordinator.AdmitAsync("s1", "S", delivery: RunDelivery.Steer);
        q1Release.TrySetResult();
        await coordinator.WaitAsync("s1");

        // Q1 交付期间到达的 steer 优先于 Q2
        Assert.Equal(new[] { "A", "Q1", "S", "Q2" }, order.ToArray());
    }

    [Fact]
    public async Task Coordinator_ResumeFalseInput_IsDeliveredOnNextWake()
    {
        var order = new ConcurrentQueue<string>();
        var coordinator = new SessionRunCoordinator(async (request, _) =>
        {
            order.Enqueue(request.Text);
            await Task.Yield();
        });

        await coordinator.AdmitAsync("s1", "silent", id: "i1", resume: false);
        await Task.Delay(50);
        Assert.Empty(order); // resume=false 记录但不调度
        Assert.Equal(1, coordinator.PendingCount("s1"));

        await coordinator.AdmitAsync("s1", "wake", id: "i2", resume: true);
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "silent", "wake" }, order.ToArray());
    }

    [Fact]
    public async Task Coordinator_Cancel_PreservesPendingInput()
    {
        var order = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var coordinator = new SessionRunCoordinator(async (request, ct) =>
        {
            order.Enqueue(request.Text);
            if (first)
            {
                first = false;
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
        });

        await coordinator.AdmitAsync("s1", "A", delivery: RunDelivery.Input);
        await started.Task;
        await coordinator.AdmitAsync("s1", "B", delivery: RunDelivery.Input);
        await coordinator.CancelAsync("s1");
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A" }, order.ToArray());
        Assert.Equal(1, coordinator.PendingCount("s1")); // 中断不删除 pending input

        await coordinator.AdmitAsync("s1", "C", delivery: RunDelivery.Input);
        await coordinator.WaitAsync("s1");
        Assert.Equal(new[] { "A", "B", "C" }, order.ToArray());
    }
}
