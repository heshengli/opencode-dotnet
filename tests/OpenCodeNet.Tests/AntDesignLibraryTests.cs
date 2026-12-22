using OpenCode.AwaUI.AntDesign;

namespace OpenCodeNet.Tests;

public sealed class AntDesignLibraryTests
{
    [Fact]
    public void TokenStylesheet_DefinesAntDesignPaletteAndDarkVariant()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var css = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCode.AwaUI.AntDesign", "Styles", "antd-tokens.css"));

        Assert.Contains("--ant-color-primary: #1677ff", css);
        Assert.Contains("--ant-color-success:", css);
        Assert.Contains("--ant-color-error:", css);
        Assert.Contains("--ant-border-radius-base:", css);
        Assert.Contains("--ant-control-height:", css);
        Assert.Contains("[data-antd-theme=\"dark\"]", css);
    }

    [Fact]
    public void ComponentLibrary_ContainsCompleteComponentSet()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var componentsDir = Path.Combine(repoRoot, "src", "OpenCode.AwaUI.AntDesign", "Components");
        var names = Directory.GetFiles(componentsDir, "*.awaui")
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet();

        Assert.Equal(17, names.Count);
        foreach (var expected in new[]
        {
            "AntButton", "AntCard", "AntTag", "AntInput", "AntAlert", "AntDivider",
            "AntBadge", "AntSwitch", "AntEmpty", "AntProgress", "AntStatistic",
            "AntAvatar", "AntListItem", "AntSpace", "AntBreadcrumb", "AntDescriptionsItem", "AntTabs",
        })
        {
            Assert.Contains(expected, names);
            Assert.True(File.Exists(Path.Combine(componentsDir, expected + ".awaui.css")), $"{expected} 缺少配套样式");
        }
    }

    [Fact]
    public void ThemeConstants_AreStable()
    {
        Assert.Equal("data-antd-theme", AntDesignTheme.ThemeAttribute);
        Assert.Equal("dark", AntDesignTheme.DarkValue);
        Assert.Equal("light", AntDesignTheme.LightValue);
    }
}
