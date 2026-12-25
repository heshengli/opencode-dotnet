using OpenCodeNet.Core.Spaces;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 core/space.ts 与 server/space-store.ts 的名称/游标/epoch 边界。</summary>
public sealed class SpaceStoreBoundaryTests
{
    private static (StructuredDatabase Db, SpaceStore Spaces) Create(TempDir ws)
    {
        var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root), workspaceRoot: ws.Root);
        return (db, new SpaceStore(db));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("a.b_c-1")]
    [InlineData("A")]
    public void ValidateName_AcceptsValidNames(string name) => SpaceStore.ValidateName(name);

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("slash/name")]
    [InlineData("emoji😀")]
    public void ValidateName_RejectsInvalidNames(string name) =>
        Assert.Throws<ArgumentException>(() => SpaceStore.ValidateName(name));

    [Fact]
    public void ValidateKey_RejectsEmptyAndTooLong()
    {
        SpaceStore.ValidateKey("k");
        Assert.Throws<ArgumentException>(() => SpaceStore.ValidateKey(""));
        Assert.Throws<ArgumentException>(() => SpaceStore.ValidateKey(new string('x', 1025)));
    }

    [Fact]
    public void ParseCursor_ValidatesEpochAndDigits()
    {
        Assert.Equal((10L, (long?)null), SpaceStore.ParseCursor("ep", "ep.10"));
        Assert.Equal((10L, (long?)20), SpaceStore.ParseCursor("ep", "ep.10.20"));
        Assert.Null(SpaceStore.ParseCursor("ep", "other.10"));
        Assert.Null(SpaceStore.ParseCursor("ep", "ep.abc"));
        Assert.Null(SpaceStore.ParseCursor("ep", "ep.1.2.3"));
        Assert.Null(SpaceStore.ParseCursor("ep", "ep.-1"));
    }

    [Fact]
    public void ResetEpoch_ChangesEpoch_AndInvalidatesOldCursors()
    {
        using var ws = new TempDir();
        var (db, spaces) = Create(ws);
        using var _ = db;
        var old = spaces.Epoch;
        spaces.Write([new SpaceChange("s", "k", "v")]);
        var sync = spaces.Sync([("s", null)]);
        var cursor = sync[0].Cursor;
        Assert.Equal(old, spaces.Epoch);

        var fresh = spaces.ResetEpoch();
        Assert.NotEqual(old, fresh);
        Assert.Equal(fresh, spaces.Epoch);
        Assert.Null(SpaceStore.ParseCursor(fresh, cursor));
    }

    [Fact]
    public void Unsubscribe_StopsDelivery_AndDetachCleansStream()
    {
        using var ws = new TempDir();
        var (db, spaces) = Create(ws);
        using var _ = db;
        var events = new List<SpaceEvent>();
        spaces.Attach("stream-1", events.Add);
        Assert.True(spaces.Subscribe("stream-1", [("s", null)]));
        Assert.Single(events); // 以 null cursor 订阅触发 resync
        Assert.Equal("experimental.space.resync", events[0].Type);
        events.Clear();

        spaces.Write([new SpaceChange("s", "k1", "v1")]);
        Assert.Single(events);
        Assert.Equal("experimental.space.updated", events[0].Type);
        events.Clear();

        Assert.True(spaces.Unsubscribe("stream-1", ["s"]));
        spaces.Write([new SpaceChange("s", "k2", "v2")]);
        Assert.Empty(events); // 退订后不再投递

        spaces.Attach("stream-2", events.Add);
        spaces.Subscribe("stream-2", [("s", null)]);
        events.Clear(); // 丢弃订阅 resync
        spaces.Detach("stream-2");
        spaces.Write([new SpaceChange("s", "k3", "v3")]);
        Assert.Empty(events); // Detach 后不再投递
    }

    [Fact]
    public void Write_RejectsInvalidSpaceAndKey()
    {
        using var ws = new TempDir();
        var (db, spaces) = Create(ws);
        using var _ = db;
        Assert.Throws<ArgumentException>(() => spaces.Write([new SpaceChange("bad space", "k", "v")]));
        Assert.Throws<ArgumentException>(() => spaces.Write([new SpaceChange("s", "", "v")]));
    }
}
