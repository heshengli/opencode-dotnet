using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed record SlashCommand(string Name, string Usage, string DescriptionKey);

/// <summary>
/// OpenCode 风格斜杠命令目录：在输入框输入 / 时展示并按前缀过滤。
/// 与 TUI 的 command palette 对齐的教学版实现。
/// </summary>
public static class SlashCommandCatalog
{
    public static IReadOnlyList<SlashCommand> All { get; } =
    [
        new("/help", "/help", "slash.help"),
        new("/clear", "/clear", "slash.clear"),
        new("/new", "/new", "slash.new"),
        new("/mode", "/mode build|plan", "slash.mode"),
        new("/terminal", "/terminal", "slash.terminal"),
        new("/settings", "/settings", "slash.settings"),
        new("/permissions", "/permissions", "slash.permissions"),
        new("/status", "/status", "slash.status"),
        new("/export", "/export", "slash.export"),
    ];

    public static IReadOnlyList<SlashCommand> Filter(string input)
    {
        var text = (input ?? "").TrimStart();
        if (!text.StartsWith('/')) return [];
        var token = text.Split(' ', 2)[0];
        return All.Where(c => c.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static bool TryParse(string input, out string name, out string arguments)
    {
        var text = (input ?? "").Trim();
        if (!text.StartsWith('/'))
        {
            name = "";
            arguments = "";
            return false;
        }
        var parts = text.Split(' ', 2);
        name = parts[0].ToLowerInvariant();
        arguments = parts.Length > 1 ? parts[1].Trim() : "";
        return true;
    }
}
