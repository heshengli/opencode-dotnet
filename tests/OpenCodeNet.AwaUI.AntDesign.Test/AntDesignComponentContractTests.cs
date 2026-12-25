using OpenCodeNet.AwaUI.AntDesign;
using OpenCodeNet.AwaUI.AntDesign.Components.X;

namespace OpenCodeNet.Tests;

/// <summary>T3：Ant Design 组件库契约（主题切换辅助 / Ant Design X 内容块 / CSS 语义变量）。</summary>
public sealed class AntDesignComponentContractTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void AntDesignTheme_NullRoot_IsSafe()
    {
        AntDesignTheme.SetDark(null, true);
        Assert.False(AntDesignTheme.IsDark(null));
        AntDesignTheme.SetDark(null, false);
        Assert.False(AntDesignTheme.IsDark(null));
    }

    [Fact]
    public void XContentBlock_DefaultsAndRecordEquality()
    {
        var a = new XContentBlock("paragraph", "hello");
        Assert.Equal("paragraph", a.Kind);
        Assert.Equal("hello", a.Text);
        Assert.Null(a.Spans);
        Assert.Null(a.Language);
        Assert.Equal(0, a.Indent);
        Assert.False(a.Checked);
        Assert.Equal(0, a.Level);

        Assert.Equal(a, new XContentBlock("paragraph", "hello"));
        Assert.NotEqual(a, new XContentBlock("code", "hello", Language: "csharp", Indent: 1, Checked: true, Level: 2));
    }

    [Fact]
    public void XInlineSpan_SupportsAllInlineKinds()
    {
        var kinds = Enum.GetValues<XInlineKind>();
        Assert.Equal(7, kinds.Length);
        Assert.Contains(XInlineKind.Link, kinds);
        Assert.Contains(XInlineKind.Image, kinds);

        var span = new XInlineSpan("OpenCodeNet", XInlineKind.Link, "https://opencode.ai");
        Assert.Equal(XInlineKind.Link, span.Kind);
        Assert.Equal("https://opencode.ai", span.Href);
        Assert.Equal(new XInlineSpan("OpenCodeNet", XInlineKind.Link, "https://opencode.ai"), span);
    }

    [Fact]
    public void TokenStylesheet_DarkVariantOverridesLightPalette()
    {
        var css = File.ReadAllText(Path.Combine(RepoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Styles", "antd-tokens.css"));
        var darkStart = css.IndexOf("[data-antd-theme=\"dark\"]", StringComparison.Ordinal);
        Assert.True(darkStart > 0);
        var dark = css[darkStart..];
        Assert.Contains("--ant-color-bg-container:", dark);
        Assert.Contains("--ant-color-text:", dark);
        Assert.Contains("--ant-color-primary: #1668dc", dark);
    }

    [Fact]
    public void ComponentStylesheets_ReferenceThemeTokens()
    {
        var dir = Path.Combine(RepoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Components");
        var files = Directory.GetFiles(dir, "*.awaui.css")
            .Concat(Directory.GetFiles(Path.Combine(dir, "X"), "*.awaui.css")).ToList();
        Assert.Equal(32, files.Count);
        Assert.All(files, f => Assert.Contains(".ant-", File.ReadAllText(f)));
        Assert.Equal(31, files.Count(f => File.ReadAllText(f).Contains("--ant-")));
    }
}
