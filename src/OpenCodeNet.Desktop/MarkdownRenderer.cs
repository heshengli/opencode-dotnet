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
    Code,
    Quote,
    Table,
}

public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, int Level = 0);

/// <summary>
/// 教学版轻量 Markdown 解析器：覆盖编码 Agent 回复里最常见的结构。
/// 不引入第三方依赖，也不做完整 CommonMark；目标是让 Assistant 输出可读。
/// </summary>
public static class MarkdownParser
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var blocks = new List<MarkdownBlock>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var inCode = false;
        var codeLanguage = "";
        var code = new StringBuilder();

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = raw.TrimEnd();

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode)
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, code.ToString().TrimEnd(), CodeLevel(codeLanguage)));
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

            if (i + 1 < lines.Length && TryParseTable(lines, i, out var table, out var consumed))
            {
                blocks.Add(table);
                i = consumed - 1;
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, Inline(line[4..]), 3));
            else if (line.StartsWith("## ", StringComparison.Ordinal))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, Inline(line[3..]), 2));
            else if (line.StartsWith("# ", StringComparison.Ordinal))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, Inline(line[2..]), 1));
            else if (line.StartsWith("> ", StringComparison.Ordinal))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Quote, Inline(line[2..])));
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Bullet, Inline(line[2..])));
            else if (TryNumbered(line, out var numbered))
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Numbered, Inline(numbered)));
            else
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, Inline(line)));
        }

        if (inCode && code.Length > 0)
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, code.ToString().TrimEnd(), CodeLevel(codeLanguage)));

        return blocks;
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
            if (r == 1) continue; // 分隔行不参与宽度计算
            for (var c = 0; c < columns; c++)
                widths[c] = Math.Max(widths[c], DisplayWidth(rows[r][c]));
        }

        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            if (r == 1)
            {
                sb.AppendLine(string.Join("-+-", widths.Select(w => new string('-', Math.Max(3, w)))));
                continue;
            }

            sb.AppendLine(string.Join(" | ", rows[r].Select((cell, c) => Inline(cell).PadRight(Math.Max(3, widths[c])))));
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
        foreach (var ch in value)
            width += ch > 127 ? 2 : 1;
        return width;
    }

    private static int CodeLevel(string language) => language.Length == 0 ? 0 : 1;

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

    private static string Inline(string value)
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
                var close = value.IndexOf(']', i + 1);
                var open = close >= 0 ? value.IndexOf('(', close + 1) : -1;
                var end = open >= 0 ? value.IndexOf(')', open + 1) : -1;
                if (close > i && open > close && end > open)
                {
                    var label = value[(i + 1)..close];
                    var url = value[(open + 1)..end];
                    sb.Append(label).Append(" (").Append(url).Append(')');
                    i = end;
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
