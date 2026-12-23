using System;
using System.Collections.Generic;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed class ChatLine
{
    private string _text = "";

    public ChatLine(string id, string role, string text, string? detail = null)
    {
        Id = id;
        Role = role;
        Timestamp = DateTime.Now.ToString("HH:mm");
        Detail = detail;
        Text = text;
    }

    public string Id { get; }
    public string Role { get; }
    public string Timestamp { get; }
    /// <summary>折叠行的展开详情（如工具活动输出、参考内容）。</summary>
    public string? Detail { get; }

    public string Text
    {
        get => _text;
        set
        {
            _text = value;
            Blocks = MarkdownParser.Parse(_text);
        }
    }

    public IReadOnlyList<MarkdownBlock> Blocks { get; private set; } = [];

    public void AppendText(string delta) => Text = _text + delta;
}
