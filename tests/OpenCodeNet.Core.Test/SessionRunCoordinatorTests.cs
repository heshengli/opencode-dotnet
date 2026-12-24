using System.Collections.Concurrent;
using OpenCodeNet.Core.Loop;

namespace OpenCodeNet.Tests;

public sealed class SessionRunCoordinatorTests
{
    [Fact]
    public async Task Submit_SerializesPerSession()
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

        await coordinator.SubmitAsync("s1", "A");
        await started.Task;
        await coordinator.SubmitAsync("s1", "B");
        await coordinator.SubmitAsync("s1", "C");
        release.TrySetResult();
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A", "B", "C" }, order.ToArray());
    }

    [Fact]
    public async Task Steer_JumpsQueue()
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

        await coordinator.SubmitAsync("s1", "A");
        await started.Task;
        await coordinator.SubmitAsync("s1", "B", RunDelivery.Queue);
        await coordinator.SteerAsync("s1", "S");
        release.TrySetResult();
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A", "S", "B" }, order.ToArray());
    }

    [Fact]
    public async Task TakeSteer_RemovesSteerAndKeepsQueue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        var coordinator = new SessionRunCoordinator(async (_, _) =>
        {
            if (first)
            {
                first = false;
                started.TrySetResult();
                await release.Task;
            }
        });

        await coordinator.SubmitAsync("s1", "A", RunDelivery.Queue);
        await started.Task;
        await coordinator.SteerAsync("s1", "S");

        Assert.True(coordinator.HasSteer("s1"));
        var steer = coordinator.TakeSteer("s1");
        Assert.NotNull(steer);
        Assert.Equal("S", steer!.Text);
        Assert.False(coordinator.HasSteer("s1"));

        release.TrySetResult();
        await coordinator.WaitAsync("s1");
    }

    [Fact]
    public async Task Cancel_StopsPendingWork()
    {
        var order = new ConcurrentQueue<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new SessionRunCoordinator(async (request, ct) =>
        {
            order.Enqueue(request.Text);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });

        await coordinator.SubmitAsync("s1", "A");
        await started.Task;
        await coordinator.SubmitAsync("s1", "B");
        await coordinator.CancelAsync("s1");
        await coordinator.WaitAsync("s1");

        Assert.Equal(new[] { "A" }, order.ToArray());
    }
}
