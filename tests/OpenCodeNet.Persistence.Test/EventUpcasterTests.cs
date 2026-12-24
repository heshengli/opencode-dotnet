using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class EventUpcasterTests
{
    [Fact]
    public void UpcastsLegacyClaimedEvent()
    {
        var legacy = new RunEventRecord(1, "s1", "run.claimed", 1, "{}", DateTimeOffset.UtcNow);

        var current = RunEventUpcaster.Upcast(legacy);

        Assert.Equal(EventVersions.Claimed, current.Version);
        Assert.Contains("legacy-v1", current.Payload);
        Assert.Contains("leaseUntil", current.Payload);
    }

    [Fact]
    public void Projector_UsesUpcastByDefault()
    {
        var now = DateTimeOffset.UtcNow;
        var events = new[]
        {
            new RunEventRecord(1, "s1", "run.enqueued", 1, "{}", now),
            new RunEventRecord(2, "s1", "run.claimed", 1, "{}", now),
            new RunEventRecord(3, "s1", "run.delivered", 1, "{}", now),
            new RunEventRecord(4, "s1", "run.idle", 1, "{}", now),
        };

        var state = RunProjector.Project("s1", events);

        Assert.Equal("idle", state.Status);
        Assert.Equal(4, state.LastSeq);
        Assert.Equal(0, state.Pending);
    }
}
