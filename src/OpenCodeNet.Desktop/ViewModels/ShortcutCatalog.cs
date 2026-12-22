using System.Collections.Generic;
using System.Linq;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed record ShortcutEntry(string Section, string TitleKey, string Keybind, string DescriptionKey);

/// <summary>
/// 快捷键单一真源表（对应 OpenCode keymap/mod.rs 的 ROWS）。
/// mod = Windows/Linux Ctrl；按 Section 分组展示。
/// </summary>
public static class ShortcutCatalog
{
    public static IReadOnlyList<ShortcutEntry> All { get; } =
    [
        // General
        new("general", "shortcut.commandPalette", "Ctrl+K", "shortcut.commandPaletteDesc"),
        new("general", "shortcut.settings", "Ctrl+,", "shortcut.settingsDesc"),
        new("general", "shortcut.theme", "Ctrl+Shift+T", "shortcut.themeDesc"),
        new("general", "shortcut.autoAccept", "Ctrl+Shift+A", "shortcut.autoAcceptDesc"),
        // Session
        new("session", "shortcut.newSession", "Ctrl+N", "shortcut.newSessionDesc"),
        new("session", "shortcut.refreshSessions", "Ctrl+Shift+R", "shortcut.refreshSessionsDesc"),
        new("session", "shortcut.cancelRun", "Esc / 停止", "shortcut.cancelRunDesc"),
        new("session", "shortcut.exportSession", "/export", "shortcut.exportSessionDesc"),
        // Navigation
        new("navigation", "shortcut.slashCommands", "/", "shortcut.slashCommandsDesc"),
        new("navigation", "shortcut.permissionsPage", "/permissions", "shortcut.permissionsPageDesc"),
        new("navigation", "shortcut.help", "/help", "shortcut.helpDesc"),
        // Prompt
        new("prompt", "shortcut.send", "Enter", "shortcut.sendDesc"),
        new("prompt", "shortcut.newline", "Shift+Enter", "shortcut.newlineDesc"),
        // Models & Terminal
        new("models", "shortcut.toggleMode", "/mode build|plan", "shortcut.toggleModeDesc"),
        new("terminal", "shortcut.toggleTerminal", "Ctrl+`", "shortcut.toggleTerminalDesc"),
        new("terminal", "shortcut.runTerminal", "Enter", "shortcut.runTerminalDesc"),
    ];

    public static IReadOnlyList<string> Sections => All.Select(e => e.Section).Distinct().ToList();

    public static IReadOnlyList<ShortcutEntry> BySection(string section) =>
        All.Where(e => e.Section == section).ToList();
}
