using OpenCodeNet.Desktop.ViewModels;

namespace OpenCodeNet.Tests;

public sealed class SlashCommandTests
{
    [Fact]
    public void Filter_OnlyMatchesSlashPrefixedInput()
    {
        Assert.Empty(SlashCommandCatalog.Filter("hello"));
        Assert.Empty(SlashCommandCatalog.Filter(""));
        Assert.Equal(SlashCommandCatalog.All.Count, SlashCommandCatalog.Filter("/").Count);
    }

    [Fact]
    public void Filter_ReturnsPrefixMatchesCaseInsensitive()
    {
        var result = SlashCommandCatalog.Filter("/mo");

        Assert.Single(result);
        Assert.Equal("/mode", result[0].Name);
        Assert.Single(SlashCommandCatalog.Filter("/PER"));
    }

    [Fact]
    public void TryParse_SplitsNameAndArguments()
    {
        Assert.True(SlashCommandCatalog.TryParse("  /mode   plan  ", out var name, out var args));
        Assert.Equal("/mode", name);
        Assert.Equal("plan", args);

        Assert.True(SlashCommandCatalog.TryParse("/clear", out name, out args));
        Assert.Equal("/clear", name);
        Assert.Equal("", args);

        Assert.False(SlashCommandCatalog.TryParse("plain text", out _, out _));
    }

    [Fact]
    public void Catalog_ContainsOpenCodeStyleCommands()
    {
        var names = SlashCommandCatalog.All.Select(c => c.Name).ToList();

        Assert.Contains("/help", names);
        Assert.Contains("/clear", names);
        Assert.Contains("/mode", names);
        Assert.Contains("/permissions", names);
        Assert.Contains("/export", names);
    }
}
