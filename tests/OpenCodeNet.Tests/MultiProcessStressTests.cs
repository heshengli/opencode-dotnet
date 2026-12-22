using System.Collections.Concurrent;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class MultiProcessStressTests
{
    [Fact]
    public async Task ThreeProcesses_ExecuteEachRequestExactlyOnce()
    {
        using var ws = new TempDir();
        var db = Path.Combine(ws.Root, "stress.db");
        var seedStore = new SqliteRunEventStore(db);
        await seedStore.InitializeAsync("s1");

        var requests = Enumerable.Range(0, 12)
            .Select(i => new RunRequest($"r{i}", "s1", $"input-{i}", RunDelivery.Input, DateTimeOffset.UtcNow))
            .ToList();
        foreach (var request in requests) await seedStore.EnqueueAsync(request);

        var handled = new ConcurrentDictionary<string, int>();
        var coordinators = new List<SessionRunCoordinator>();
        for (var p = 0; p < 3; p++)
        {
            var store = new SqliteRunEventStore(db);
            var coordinator = new SessionRunCoordinator(async (request, _) =>
            {
                handled.AddOrUpdate(request.Id, 1, (_, count) => count + 1);
                await Task.Yield();
            }, store);
            await coordinator.RestoreAsync(requests);
            coordinators.Add(coordinator);
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (handled.Count < requests.Count && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20);

        foreach (var coordinator in coordinators) await coordinator.CancelAsync("s1");
        await Task.WhenAll(coordinators.Select(c => c.WaitAsync("s1")));

        Assert.Equal(requests.Count, handled.Count);
        Assert.All(requests, r => Assert.Equal(1, handled[r.Id]));

        var events = await seedStore.ReadEventsAsync("s1");
        Assert.Equal(requests.Count, events.Count(e => e.Type == "run.delivered"));
        Assert.True(events.Count(e => e.Type == "run.claimed") >= requests.Count);
    }
}
