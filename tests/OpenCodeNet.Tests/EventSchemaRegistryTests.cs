using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

public sealed class EventSchemaRegistryTests
{
    [Fact]
    public void Registry_ReportsCurrentVersionAndCompatibility()
    {
        Assert.Equal(2, EventSchemaRegistry.Current("run.delivered")!.Version);
        Assert.True(EventSchemaRegistry.CanRead("run.delivered", 1));
        Assert.True(EventSchemaRegistry.CanRead("run.delivered", 2));
        Assert.False(EventSchemaRegistry.CanRead("run.unknown", 1));
    }

    [Fact]
    public void Validate_UpcastsLegacyPayload()
    {
        var legacy = new RunEventRecord(
            1, "s1", "run.delivered", 1, "{\"requestId\":\"r1\"}", DateTimeOffset.UtcNow);

        var result = EventSchemaRegistry.Validate(legacy);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_RejectsMissingRequiredField()
    {
        var invalid = new RunEventRecord(
            1, "s1", "run.claimed", 2, "{\"ownerId\":\"p1\"}", DateTimeOffset.UtcNow);

        var result = EventSchemaRegistry.Validate(invalid, upcast: false);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("leaseUntil"));
    }
}
