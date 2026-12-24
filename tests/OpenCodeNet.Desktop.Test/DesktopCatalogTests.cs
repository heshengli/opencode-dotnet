using OpenCodeNet.Desktop.ViewModels;

namespace OpenCodeNet.Tests;

public sealed class DesktopCatalogTests
{
    [Fact]
    public void SwitcherCommands_AreOrderedByOrder()
    {
        var orders = SwitcherCatalog.Commands.Select(c => c.Order).ToList();

        Assert.Equal(orders.OrderBy(x => x), orders);
        Assert.Equal(SwitcherCatalog.Commands.Count, orders.Distinct().Count());
    }

    [Fact]
    public void SwitcherFilter_MatchesKeywordsAndIsCaseInsensitive()
    {
        Assert.Equal(SwitcherCatalog.Commands.Count, SwitcherCatalog.FilterCommands("").Count);
        Assert.Contains(SwitcherCatalog.FilterCommands("permission"), c => c.Id == "open-permissions");
        Assert.Contains(SwitcherCatalog.FilterCommands("权限"), c => c.Id == "open-permissions");
        Assert.Contains(SwitcherCatalog.FilterCommands("TERMINAL"), c => c.Id == "toggle-terminal");
        Assert.Empty(SwitcherCatalog.FilterCommands("zzzz-no-match"));
    }

    [Fact]
    public void SwitcherMatches_WorksOnMultipleFields()
    {
        Assert.True(SwitcherCatalog.Matches("hello", "ignored", "Hello World"));
        Assert.False(SwitcherCatalog.Matches("xyz", "alpha", "beta"));
        Assert.True(SwitcherCatalog.Matches("", "anything"));
    }

    [Fact]
    public void ShortcutCatalog_HasGroupedEntries()
    {
        Assert.NotEmpty(ShortcutCatalog.Sections);
        Assert.Equal(ShortcutCatalog.All.Count, ShortcutCatalog.Sections.Sum(s => ShortcutCatalog.BySection(s).Count));
        Assert.Contains(ShortcutCatalog.All, e => e.Keybind == "Ctrl+K");
    }
}
