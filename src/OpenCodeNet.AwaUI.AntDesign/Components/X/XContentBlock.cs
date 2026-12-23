using System.Collections.Generic;

namespace OpenCodeNet.AwaUI.AntDesign.Components.X;

public enum XInlineKind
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
public sealed record XInlineSpan(string Text, XInlineKind Kind = XInlineKind.Plain, string? Href = null);

/// <summary>
/// Ant Design X 气泡内的通用内容块（heading / paragraph / bullet / numbered / task / code / quote / table / hr / think / system）。
/// 与宿主 UI 的 Markdown 解析解耦，由调用方把领域块映射为通用块。
/// Spans 为行内富文本片段；Language 为代码块语言；Indent 为列表缩进层级；Checked 为任务勾选态。
/// </summary>
public sealed record XContentBlock(
    string Kind,
    string Text,
    IReadOnlyList<XInlineSpan>? Spans = null,
    string? Language = null,
    int Indent = 0,
    bool Checked = false,
    int Level = 0);
