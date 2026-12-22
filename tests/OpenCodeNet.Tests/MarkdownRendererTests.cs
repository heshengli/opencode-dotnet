using OpenCodeNet.Desktop;

namespace OpenCodeNet.Tests;

public sealed class MarkdownRendererTests
{
    [Fact]
    public void ParsesTable()
    {
        var blocks = MarkdownParser.Parse("""
            前情

            | 模块 | 状态 |
            | --- | --- |
            | Core | 完成 |
            | CLI | 可运行 |

            后续
            """);

        var table = Assert.Single(blocks, b => b.Kind == MarkdownBlockKind.Table);
        Assert.Equal(2, table.Level);
        Assert.Contains("模块", table.Text);
        Assert.Contains("Core", table.Text);
        Assert.Contains("|", table.Text);
    }

    [Fact]
    public void RendersInlineLinks()
    {
        var blocks = MarkdownParser.Parse("参见 [OpenCode 文档](https://opencode.ai) 与 `code`.");

        var paragraph = Assert.Single(blocks);
        Assert.Equal("参见 OpenCode 文档 (https://opencode.ai) 与 'code'.", paragraph.Text);
    }

    [Fact]
    public void TableDoesNotSwallowFollowingParagraph()
    {
        var blocks = MarkdownParser.Parse("""
            | A | B |
            | --- | --- |
            | 1 | 2 |

            结束
            """);

        Assert.Equal(2, blocks.Count);
        Assert.Equal(MarkdownBlockKind.Table, blocks[0].Kind);
        Assert.Equal(MarkdownBlockKind.Paragraph, blocks[1].Kind);
        Assert.Equal("结束", blocks[1].Text);
    }
}
