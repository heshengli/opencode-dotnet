using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed record SwitcherCommand(
    string Id,
    string TitleKey,
    string DescriptionKey,
    int Order,
    string Keywords);

/// <summary>
/// 统一命令面板（对应 OpenCode features/switcher 的 Command Registry）。
/// 命令顺序由静态 order 常量表控制，新增命令不会悄悄排到末尾。
/// </summary>
public static class SwitcherCatalog
{
    public static IReadOnlyList<SwitcherCommand> Commands { get; } =
    [
        new("new-session", "switcher.newSession", "switcher.newSessionDesc", 10, "new session 新建 会话"),
        new("toggle-mode", "switcher.toggleMode", "switcher.toggleModeDesc", 20, "mode build plan 模式"),
        new("toggle-terminal", "switcher.toggleTerminal", "switcher.toggleTerminalDesc", 30, "terminal 终端"),
        new("open-settings", "switcher.openSettings", "switcher.openSettingsDesc", 40, "settings preferences 设置 偏好"),
        new("open-permissions", "switcher.openPermissions", "switcher.openPermissionsDesc", 50, "permission rules 权限 规则"),
        new("export-session", "switcher.exportSession", "switcher.exportSessionDesc", 60, "export markdown 导出"),
        new("clear-timeline", "switcher.clearTimeline", "switcher.clearTimelineDesc", 70, "clear 清空 对话"),
        new("toggle-theme", "switcher.toggleTheme", "switcher.toggleThemeDesc", 80, "theme dark light 主题 深色 浅色"),
        new("toggle-auto-accept", "switcher.toggleAutoAccept", "switcher.toggleAutoAcceptDesc", 90, "auto accept 自动 接受"),
        new("refresh-sessions", "switcher.refreshSessions", "switcher.refreshSessionsDesc", 100, "refresh 刷新 会话"),
        new("stop-run", "switcher.stopRun", "switcher.stopRunDesc", 110, "stop cancel 停止 取消"),
        new("ant-design-gallery", "switcher.antDesignGallery", "switcher.antDesignGalleryDesc", 120, "antd design ant design 组件库 画廊 gallery"),
    ];

    public static IReadOnlyList<SwitcherCommand> FilterCommands(string? query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return Commands;
        return Commands.Where(c =>
            c.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.TitleKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.DescriptionKey.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static bool Matches(string? query, params string[] fields)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return true;
        return fields.Any(f => f.Contains(q, StringComparison.OrdinalIgnoreCase));
    }
}
