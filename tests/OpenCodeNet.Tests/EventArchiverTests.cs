using OpenCodeNet.Core.Loop;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class EventArchiverTests
{
    [Fact]
    public async Task Archive_MovesOldEventsAndKeepsFullHistory()
    {
        using var ws = new TempDir();
        var db = Path.Combine(ws.Root, "runs.db");
        var store = new SqliteRunEventStore(db);

        for (var i = 0; i < 6; i++)
        {
            var id = $"r{i}";
            await store.EnqueueAsync(new RunRequest(id, "s1", $"input-{i}", RunDelivery.Input, DateTimeOffset.UtcNow));
            await store.ClaimAsync("s1");
            await store.MarkDeliveredAsync(id);
            await store.IdleAsync("s1");
        }

        var before = await store.ReadEventsAsync("s1");
        var archiver = new SqliteEventArchiver(db);
        var result = await archiver.ArchiveAsync("s1", keepRecent: 2);

        var active = await store.ReadEventsAsync("s1");
        var all = await archiver.ReadAllEventsAsync("s1");

        Assert.True(result.Archived > 0);
        Assert.True(active.Count < all.Count);
        Assert.Equal(before.Count + 1, all.Count);
        Assert.Contains(all, e => e.Type == "run.archived");
        Assert.NotNull(EventSchemaRegistry.Current("run.archived"));

        var compaction = await archiver.CompactAsync("s1", keepRecent: 1);
        var snapshot = await archiver.ReadSnapshotAsync("s1");
        var replay = await archiver.ReplayAsync("s1");

        Assert.True(compaction.Changed);
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.Seq > 0);
        Assert.Equal("idle", replay.Status);
        Assert.NotNull(EventSchemaRegistry.Current("run.compacted"));
    }
}
