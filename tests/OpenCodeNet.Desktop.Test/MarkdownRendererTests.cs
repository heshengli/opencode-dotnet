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

    [Fact]
    public void ParsesRichInlineSpans()
    {
        var spans = MarkdownParser.ParseInline("**粗体** *斜体* `代码` ~~删除~~ [链接](https://opencode.ai)");
        Assert.Contains(spans, s => s.Kind == InlineKind.Bold && s.Text == "粗体");
        Assert.Contains(spans, s => s.Kind == InlineKind.Italic && s.Text == "斜体");
        Assert.Contains(spans, s => s.Kind == InlineKind.Code && s.Text == "代码");
        Assert.Contains(spans, s => s.Kind == InlineKind.Strike && s.Text == "删除");
        Assert.Contains(spans, s => s.Kind == InlineKind.Link && s.Text == "链接" && s.Href == "https://opencode.ai");
    }

    [Fact]
    public void ParsesHeadingsTasksCodeLanguageAndRule()
    {
        var blocks = MarkdownParser.Parse("""
            ## 标题二

            - [x] 已完成
            - [ ] 待办

            ```csharp
            var x = 1;
            ```

            ---
            """);
        Assert.Contains(blocks, b => b.Kind == MarkdownBlockKind.Heading && b.Level == 2);
        Assert.Contains(blocks, b => b.Kind == MarkdownBlockKind.Task && b.Checked);
        Assert.Contains(blocks, b => b.Kind == MarkdownBlockKind.Task && !b.Checked);
        var code = Assert.Single(blocks, b => b.Kind == MarkdownBlockKind.Code);
        Assert.Equal("csharp", code.Language);
        Assert.Contains(blocks, b => b.Kind == MarkdownBlockKind.HorizontalRule);
    }

    [Fact]
    public void ExtractsThinkBlockForFolding()
    {
        var blocks = MarkdownParser.Parse("<think>\n先分析问题\n</think>\n\n最终答案");
        var think = Assert.Single(blocks, b => b.Kind == MarkdownBlockKind.Think);
        Assert.Contains("先分析问题", think.Text);
        Assert.Contains(blocks, b => b.Kind == MarkdownBlockKind.Paragraph && b.Text == "最终答案");
    }
}
