using OpenCodeNet.Core.Infrastructure;

namespace OpenCodeNet.Tests;

public sealed class InfrastructureTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    [Fact]
    public void BlobStore_DeduplicatesAndRoundTrips()
    {
        var store = new BlobStore(_ws.Root);
        var h1 = store.PutText("hello blob");
        var h2 = store.PutText("hello blob");
        Assert.Equal(h1, h2);
        Assert.Equal(64, h1.Length);
        Assert.Equal("hello blob", store.GetText(h1));
        Assert.True(store.Exists(h1));
        Assert.True(store.Delete(h1));
        Assert.False(store.Exists(h1));
        Assert.Null(store.Get("../escape"));
    }

    [Fact]
    public void AutomationStore_CRUDAndToggle()
    {
        var store = new AutomationStore(_ws.Root);
        var a = store.Add("每日构建", "运行 dotnet build", "cron", "0 9 * * *");
        Assert.Single(store.List());
        Assert.Equal("cron", store.List()[0].Trigger);
        Assert.True(store.SetEnabled(a.Id, false));
        Assert.False(store.List()[0].Enabled);
        Assert.True(store.MarkRun(a.Id));
        Assert.NotNull(store.List()[0].LastRun);
        Assert.True(store.Remove(a.Id));
        Assert.Empty(store.List());
    }

    [Fact]
    public void WorktreeManager_HandlesNonGitDirectory()
    {
        var wm = new WorktreeManager(_ws.Root);
        Assert.Null(wm.DiscoverRepo());
        Assert.Empty(wm.List());
        var r = wm.Create(Path.Combine(_ws.Root, "wt"));
        Assert.False(r.Success);
    }
}
