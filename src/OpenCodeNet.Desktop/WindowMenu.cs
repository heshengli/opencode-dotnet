using System;
using System.Collections.Generic;
using OpenCodeNet.Desktop.ViewModels;

namespace OpenCodeNet.Desktop;

/// <summary>自绘菜单项（对齐 OpenCode / VS Code 桌面端）。</summary>
public sealed record MenuItemSpec(string Label, string? Gesture = null, bool IsSeparator = false, Action? Click = null);

/// <summary>自绘菜单分组（文件/编辑/查看/帮助）。</summary>
public sealed record MenuGroupSpec(string Label, IReadOnlyList<MenuItemSpec> Items);

/// <summary>
/// 主窗体自绘菜单栏定义（对齐 OpenCode / VS Code 桌面端）：
/// 文件(F) 编辑(E) 查看(V) 帮助(H)，全部由主题色板控制，不再使用 Win32 原生菜单。
/// 菜单动作在点击时懒解析 App.MainVm。
/// </summary>
public static class WindowMenu
{
    private static MainViewModel? Vm => App.MainVm;

    private static MenuItemSpec Item(string label, Action click, string? gesture = null) =>
        new(label, gesture, false, click);

    private static MenuItemSpec Sep() => new("", null, true, null);

    public static IReadOnlyList<MenuGroupSpec> BuildGroups() =>
    [
        new("文件(F)",
        [
            Item("新建会话", () => Vm?.NewSession(), "Ctrl + Shift + N"),
            Sep(),
            Item("设置...", () => Vm?.OpenSettings(), "Ctrl + ,"),
            Item("切换深色 / 浅色主题", () => Vm?.CycleTheme()),
            Sep(),
            Item("退出", () => Vm?.WindowExit(), "Alt + F4"),
        ]),
        new("编辑(E)",
        [
            Item("撤销", () => Vm?.EditUndo(), "Ctrl + Z"),
            Item("恢复", () => Vm?.EditRedo(), "Ctrl + Y"),
            Sep(),
            Item("剪切", () => Vm?.EditCut(), "Ctrl + X"),
            Item("复制", () => Vm?.EditCopy(), "Ctrl + C"),
            Item("粘贴", () => Vm?.EditPaste(), "Ctrl + V"),
        ]),
        new("查看(V)",
        [
            Item("命令面板", () => Vm?.OpenSwitcher(), "Ctrl + K"),
            Item("刷新会话", () => Vm?.RefreshSessions()),
            Item("终端", () => Vm?.ToggleTerminal()),
            Sep(),
            Item("全屏", () => Vm?.ToggleFullscreen(Vm.Window), "F11"),
            Sep(),
            Item("放大", () => Vm?.ZoomIn(), "Ctrl + ="),
            Item("缩小", () => Vm?.ZoomOut(), "Ctrl + -"),
            Item("重置缩放", () => Vm?.ZoomReset(), "Ctrl + NumPad0"),
            Sep(),
            Item("最大化 / 还原", () => Vm?.WindowToggleMaximize()),
        ]),
        new("帮助(H)",
        [
            Item("显示更新日志", () => Vm?.OpenUrl("https://github.com/anomalyco/opencode/releases")),
            Sep(),
            Item("切换开发人员工具", () => Vm?.ToggleDevTools(), "Ctrl + Shift + I"),
            Item("Ant Design 组件库", () => Vm?.OpenAntDesignGallery()),
            Item("报告问题", () => Vm?.OpenUrl("https://github.com/anomalyco/opencode/issues"), "Ctrl + K Ctrl + R"),
            Item("帮助文档", () => Vm?.OpenUrl("https://opencode.ai/docs")),
            Item("联系我们", () => Vm?.OpenUrl("https://opencode.ai")),
            Item("在文件夹中打开日志", () => Vm?.OpenLogFolder()),
            Sep(),
            Item("检查更新...", () => Vm?.CheckForUpdates()),
            Sep(),
            Item("关于", () => Vm?.OpenSwitcherSetting("about")),
        ]),
    ];
}
