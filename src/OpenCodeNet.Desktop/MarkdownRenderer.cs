using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenCodeNet.Desktop;

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    Bullet,
    Numbered,
    Task,
    Code,
    Quote,
    Table,
    HorizontalRule,
    Think,
}

public enum InlineKind
{
    Plain,
    Bold,
    Italic,
    Code,
    Strike,
    Link,
    Image,
}

/// <summary>行内富文本片段。</summary>
public sealed record InlineSpan(string Text, InlineKind Kind = InlineKind.Plain, string? Href = null);

/// <summary>
/// Markdown 块：Text 为纯文本回退（兼容旧逻辑/测试），Spans 为行内富文本片段，
/// Language 为代码块语言，Indent 为列表缩进层级，Checked 为任务列表勾选态。
/// </summary>
public sealed record MarkdownBlock(
    MarkdownBlockKind Kind,
    string Text,
    int Level = 0,
    string? Language = null,
    IReadOnlyList<InlineSpan>? Spans = null,
    int Indent = 0,
    bool Checked = false)
{
    public IReadOnlyList<InlineSpan> InlineSpans =>
        Spans ?? (SpansCache ??= [new InlineSpan(Text)]);

    private IReadOnlyList<InlineSpan>? SpansCache;
}

/// <summary>
/// 参考 OpenCode 的完整富文本 Markdown 解析器（无第三方依赖）。
/// 行内：粗体/斜体/行内代码/删除线/链接/图片；
/// 块级：标题(1-6)/无序与有序列表/任务列表/代码块(带语言)/引用/表格/水平线/段落；
/// 以及 &lt;think&gt;...&lt;/think&gt; 思考过程块（默认折叠由 UI 控制）。
/// </summary>
public static class MarkdownParser
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var blocks = new List<MarkdownBlock>();
        // 先把 <think> 段抽离成 Think 块，其余正常解析
        var body = ExtractThinkBlocks(text, blocks);
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var inCode = false;
        var codeLanguage = "";
        var code = new StringBuilder();

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = raw.TrimEnd();

            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                var fence = line[..3];
                if (inCode)
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, code.ToString().TrimEnd(), 1, codeLanguage));
                    code.Clear();
                    inCode = false;
                    codeLanguage = "";
                }
                else
                {
                    inCode = true;
                    codeLanguage = line[3..].Trim();
                }
                continue;
            }

            if (inCode)
            {
                code.AppendLine(raw);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (IsHorizontalRule(line))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.HorizontalRule, ""));
                continue;
            }

            if (i + 1 < lines.Length && TryParseTable(lines, i, out var table, out var consumed))
            {
                blocks.Add(table);
                i = consumed - 1;
                continue;
            }

            var heading = ParseHeading(line);
            if (heading is not null)
            {
                blocks.Add(heading);
                continue;
            }

            if (line.StartsWith("> ", StringComparison.Ordinal) || line == ">")
            {
                var quoteText = line.Length > 2 ? line[2..] : "";
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Quote, PlainText(quoteText), 0, Spans: ParseInline(quoteText)));
                continue;
            }

            var indent = CountIndent(raw);
            var trimmed = line.TrimStart();
            var task = ParseTask(trimmed, indent);
            if (task is not null)
            {
                blocks.Add(task);
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal) || trimmed.StartsWith("+ ", StringComparison.Ordinal))
            {
                var content = trimmed[2..];
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Bullet, PlainText(content), 0, Spans: ParseInline(content), Indent: indent));
                continue;
            }

            if (TryNumbered(trimmed, out var numbered))
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Numbered, PlainText(numbered), 0, Spans: ParseInline(numbered), Indent: indent));
                continue;
            }

            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, PlainText(line), 0, Spans: ParseInline(line)));
        }

        if (inCode && code.Length > 0)
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, code.ToString().TrimEnd(), 1, codeLanguage));

        return blocks;
    }

    /// <summary>抽出 &lt;think&gt;…&lt;/think&gt; 中的思考内容（含未闭合的流式场景）。</summary>
    private static string ExtractThinkBlocks(string text, List<MarkdownBlock> blocks)
    {
        var sb = new StringBuilder(text.Length);
        var pos = 0;
        while (pos < text.Length)
        {
            var open = text.IndexOf("<think>", pos, StringComparison.OrdinalIgnoreCase);
            if (open < 0) break;
            var close = text.IndexOf("</think>", open + 7, StringComparison.OrdinalIgnoreCase);
            if (close < 0)
            {
                // 流式未闭合：整段作为思考内容
                var rest = text[(open + 7)..].Trim();
                if (rest.Length > 0)
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Think, rest));
                return sb.ToString();
            }
            var content = text[(open + 7)..close].Trim();
            if (content.Length > 0)
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Think, content));
            sb.Append(text[pos..open]);
            pos = close + 8;
        }
        if (pos == 0) return text;
        sb.Append(text[pos..]);
        return sb.ToString();
    }

    private static MarkdownBlock? ParseHeading(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#') level++;
        if (level is < 1 or > 6) return null;
        if (level == line.Length || line[level] != ' ') return null;
        var content = line[(level + 1)..].Trim();
        return new MarkdownBlock(MarkdownBlockKind.Heading, PlainText(content), level, Spans: ParseInline(content));
    }

    private static MarkdownBlock? ParseTask(string trimmed, int indent)
    {
        if (trimmed.Length < 4) return null;
        if (trimmed.StartsWith("- [ ] ", StringComparison.Ordinal) || trimmed.StartsWith("* [ ] ", StringComparison.Ordinal))
            return new MarkdownBlock(MarkdownBlockKind.Task, PlainText(trimmed[6..]), 0, Spans: ParseInline(trimmed[6..]), Indent: indent, Checked: false);
        if (trimmed.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("* [x] ", StringComparison.OrdinalIgnoreCase))
            return new MarkdownBlock(MarkdownBlockKind.Task, PlainText(trimmed[6..]), 0, Spans: ParseInline(trimmed[6..]), Indent: indent, Checked: true);
        return null;
    }

    private static bool IsHorizontalRule(string line)
    {
        var s = line.Trim();
        if (s.Length < 3) return false;
        var ch = s[0];
        if (ch != '-' && ch != '*' && ch != '_') return false;
        return s.All(c => c == ch || c == ' ');
    }

    private static int CountIndent(string line)
    {
        var n = 0;
        while (n < line.Length && (line[n] == ' ' || line[n] == '\t')) n++;
        return line.Any(c => c == '\t') ? n / 2 + n : n / 2;
    }

    private static bool TryParseTable(
        string[] lines,
        int start,
        out MarkdownBlock block,
        out int consumed)
    {
        block = default!;
        consumed = start;

        var header = lines[start].Trim();
        if (!IsTableRow(header) || start + 1 >= lines.Length) return false;
        var separator = lines[start + 1].Trim();
        if (!IsSeparator(separator)) return false;

        var rows = new List<string[]> { SplitRow(header), SplitRow(separator) };
        var i = start + 2;
        while (i < lines.Length)
        {
            var line = lines[i].Trim();
            if (!IsTableRow(line)) break;
            rows.Add(SplitRow(line));
            i++;
        }

        var columns = rows.Max(r => r.Length);
        for (var c = 0; c < rows.Count; c++)
        {
            var row = rows[c];
            while (row.Length < columns) Array.Resize(ref row, columns);
            rows[c] = row;
        }

        var widths = new int[columns];
        for (var r = 0; r < rows.Count; r++)
        {
            if (r == 1) continue;
            for (var c = 0; c < columns; c++)
                widths[c] = Math.Max(widths[c], DisplayWidth(PlainText(rows[r][c])));
        }

        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            if (r == 1)
            {
                sb.AppendLine(string.Join("-+-", widths.Select(w => new string('-', Math.Max(3, w)))));
                continue;
            }
            sb.AppendLine(string.Join(" | ", rows[r].Select((cell, c) => PlainText(cell).PadRight(Math.Max(3, widths[c])))));
        }

        block = new MarkdownBlock(MarkdownBlockKind.Table, sb.ToString().TrimEnd(), columns);
        consumed = i;
        return true;
    }

    private static bool IsTableRow(string line) =>
        line.Contains('|') && line.Trim().Trim('|').Contains('|');

    private static bool IsSeparator(string line)
    {
        if (!IsTableRow(line)) return false;
        var cells = SplitRow(line);
        return cells.Length > 0 && cells.All(c => c.Trim().Length > 0 && c.Trim().All(ch => ch == '-' || ch == ':'));
    }

    private static string[] SplitRow(string line) => line.Trim().Trim('|').Split('|');

    private static int DisplayWidth(string value)
    {
        var width = 0;
        foreach (var ch in value) width += ch > 127 ? 2 : 1;
        return width;
    }

    private static bool TryNumbered(string line, out string content)
    {
        content = line;
        var i = 0;
        while (i < line.Length && char.IsDigit(line[i])) i++;
        if (i == 0 || i + 1 >= line.Length) return false;
        if (line[i] != '.' || line[i + 1] != ' ') return false;
        content = line[(i + 2)..];
        return true;
    }

    /// <summary>把行内 Markdown 解析为富文本片段列表。</summary>
    public static IReadOnlyList<InlineSpan> ParseInline(string value)
    {
        var spans = new List<InlineSpan>();
        var plain = new StringBuilder();
        var i = 0;

        void Flush()
        {
            if (plain.Length == 0) return;
            spans.Add(new InlineSpan(plain.ToString()));
            plain.Clear();
        }

        while (i < value.Length)
        {
            // 行内代码 `...`（最高优先级，内部不解析其它标记）
            if (value[i] == '`')
            {
                var end = value.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    spans.Add(new InlineSpan(value[(i + 1)..end], InlineKind.Code));
                    i = end + 1;
                    continue;
                }
            }

            // 图片 ![alt](url)
            if (value[i] == '!' && i + 1 < value.Length && value[i + 1] == '[')
            {
                if (TryParseLink(value, i + 1, out var label, out var url, out var end))
                {
                    Flush();
                    spans.Add(new InlineSpan(label, InlineKind.Image, url));
                    i = end;
                    continue;
                }
            }

            // 链接 [label](url)
            if (value[i] == '[')
            {
                if (TryParseLink(value, i, out var label, out var url, out var end))
                {
                    Flush();
                    spans.Add(new InlineSpan(label, InlineKind.Link, url));
                    i = end;
                    continue;
                }
            }

            // 粗体 **...** 或 __...__
            if ((value[i] == '*' || value[i] == '_') && i + 1 < value.Length && value[i + 1] == value[i])
            {
                var marker = value[i];
                var end = FindClosing(value, i + 2, new string(marker, 2));
                if (end > i + 2)
                {
                    Flush();
                    foreach (var inner in ParseInline(value[(i + 2)..end]))
                        spans.Add(inner.Kind == InlineKind.Plain
                            ? inner with { Kind = InlineKind.Bold }
                            : inner);
                    i = end + 2;
                    continue;
                }
            }

            // 删除线 ~~...~~
            if (value[i] == '~' && i + 1 < value.Length && value[i + 1] == '~')
            {
                var end = FindClosing(value, i + 2, "~~");
                if (end > i + 2)
                {
                    Flush();
                    foreach (var inner in ParseInline(value[(i + 2)..end]))
                        spans.Add(inner.Kind == InlineKind.Plain
                            ? inner with { Kind = InlineKind.Strike }
                            : inner);
                    i = end + 2;
                    continue;
                }
            }

            // 斜体 *...* 或 _..._
            if (value[i] == '*' || value[i] == '_')
            {
                var end = FindClosing(value, i + 1, value[i].ToString());
                if (end > i + 1)
                {
                    Flush();
                    foreach (var inner in ParseInline(value[(i + 1)..end]))
                        spans.Add(inner.Kind == InlineKind.Plain
                            ? inner with { Kind = InlineKind.Italic }
                            : inner);
                    i = end + 1;
                    continue;
                }
            }

            plain.Append(value[i]);
            i++;
        }
        Flush();
        return spans.Count > 0 ? spans : [new InlineSpan("")];
    }

    private static bool TryParseLink(string value, int bracket, out string label, out string url, out int end)
    {
        label = "";
        url = "";
        end = bracket;
        var close = value.IndexOf(']', bracket + 1);
        if (close < 0) return false;
        var open = close + 1 < value.Length && value[close + 1] == '(' ? close + 1 : -1;
        if (open < 0) return false;
        var paren = value.IndexOf(')', open + 1);
        if (paren < 0) return false;
        label = value[(bracket + 1)..close];
        url = value[(open + 1)..paren].Trim();
        end = paren + 1;
        return true;
    }

    private static int FindClosing(string value, int start, string marker)
    {
        for (var i = start; i + marker.Length <= value.Length; i++)
        {
            if (value.AsSpan(i, marker.Length).SequenceEqual(marker)) return i;
        }
        return -1;
    }

    /// <summary>纯文本回退（与旧版 Inline 行为兼容：链接保留 (url)，代码保留 'code'）。</summary>
    private static string PlainText(string value)
    {
        var sb = new StringBuilder(value.Length);
        var inCode = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '`')
            {
                inCode = !inCode;
                sb.Append('\'');
                continue;
            }
            if (!inCode && value[i] == '[')
            {
                if (TryParseLink(value, i, out var label, out var url, out var end))
                {
                    sb.Append(label).Append(" (").Append(url).Append(')');
                    i = end - 1;
                    continue;
                }
            }
            if (!inCode && (value[i] == '*' || value[i] == '_') && i + 1 < value.Length && value[i + 1] == value[i])
            {
                i++;
                continue;
            }
            sb.Append(value[i]);
        }
        return sb.ToString();
    }
}
