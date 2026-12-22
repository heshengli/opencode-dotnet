using OpenCodeNet.Core.Loop;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class SqliteRunEventStoreTests
{
    [Fact]
    public async Task EnqueueAndDeliver_AppendsEvents()
    {
        using var ws = new TempDir();
        var store = new SqliteRunEventStore(Path.Combine(ws.Root, "runs.db"));
        await store.InitializeAsync("s1");

        var request = new RunRequest("r1", "s1", "hello", RunDelivery.Input, DateTimeOffset.UtcNow);
        await store.EnqueueAsync(request);
        await store.ClaimAsync("s1");
        await store.MarkDeliveredAsync("r1");
        await store.IdleAsync("s1");

        var events = await store.ReadEventsAsync("s1");
        Assert.Equal(new[] { "run.enqueued", "run.claimed", "run.delivered", "run.idle" }, events.Select(e => e.Type));
        Assert.Equal(1, events.First().Version);
        Assert.Contains("hello", events.First().Payload);
    }

    [Fact]
    public async Task TryClaim_IsExclusiveUntilRelease()
    {
        using var ws = new TempDir();
        var path = Path.Combine(ws.Root, "runs.db");
        var a = new SqliteRunEventStore(path);
        var b = new SqliteRunEventStore(path);
        await a.InitializeAsync("s1");

        Assert.True(await a.TryClaimAsync("s1", "proc-A", TimeSpan.FromMinutes(5)));
        Assert.False(await b.TryClaimAsync("s1", "proc-B", TimeSpan.FromMinutes(5)));
        Assert.True(await a.TryClaimAsync("s1", "proc-A", TimeSpan.FromMinutes(5)));

        await a.IdleAsync("s1", "proc-A");
        Assert.True(await b.TryClaimAsync("s1", "proc-B", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Projector_ReplaysEventsToState()
    {
        using var ws = new TempDir();
        var store = new SqliteRunEventStore(Path.Combine(ws.Root, "runs.db"));
        await store.InitializeAsync("s1");
        await store.EnqueueAsync(new RunRequest("r1", "s1", "A", RunDelivery.Input, DateTimeOffset.UtcNow));
        await store.ClaimAsync("s1");
        await store.MarkDeliveredAsync("r1");
        await store.IdleAsync("s1");

        var events = await store.ReadEventsAsync("s1");
        var state = RunProjector.Project("s1", events);

        Assert.Equal("idle", state.Status);
        Assert.Equal(4, state.LastSeq);
        Assert.Equal(0, state.Pending);
        Assert.False(state.Claimed);
        var tail = await store.ReadEventsAsync("s1", afterSeq: 2);
        Assert.Equal(2, tail.Count);
    }

    [Fact]
    public async Task Recover_RestoresPendingAfterCrash()
    {
        using var ws = new TempDir();
        var path = Path.Combine(ws.Root, "runs.db");
        var store = new SqliteRunEventStore(path);
        await store.InitializeAsync("s1");

        await store.EnqueueAsync(new RunRequest("r1", "s1", "A", RunDelivery.Queue, DateTimeOffset.UtcNow));
        await store.EnqueueAsync(new RunRequest("r2", "s1", "B", RunDelivery.Steer, DateTimeOffset.UtcNow.AddSeconds(1)));
        await store.ClaimAsync("s1"); // 模拟消费者崩溃：claimed=1，未 delivered

        var recoveredStore = new SqliteRunEventStore(path);
        var pending = await recoveredStore.RecoverAsync("s1");

        Assert.Equal(new[] { "r1", "r2" }, pending.Select(r => r.Id));
        var events = await recoveredStore.ReadEventsAsync("s1");
        Assert.Contains(events, e => e.Type == "run.recovered");
    }
}
