using System.Collections.Generic;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed class ChatLine
{
    private string _text = "";

    public ChatLine(string id, string role, string text)
    {
        Id = id;
        Role = role;
        Text = text;
    }

    public string Id { get; }
    public string Role { get; }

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
