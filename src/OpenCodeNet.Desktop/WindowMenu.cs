using System;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCodeNet.Desktop.ViewModels;

namespace OpenCodeNet.Desktop;

/// <summary>
/// 主窗体原生菜单栏（对齐 OpenCode / VS Code 桌面端）：
/// 文件(F) 编辑(E) 查看(V) 帮助(H)，并由应用受控地管理窗口状态（全屏/缩放/最大化等）。
/// 通过 UIHost.MenuBar 挂载，菜单项为 Win32 原生菜单，支持快捷键 Gesture 与分隔线。
/// 菜单动作在点击时懒解析 App.MainVm，避免挂载时序问题。
/// </summary>
public static class WindowMenu
{
    public static void Install(UIHost? host)
    {
        if (host is null) return;
        var menuBar = host.MenuBar;
        if (menuBar is null || !menuBar.IsSupported) return;

        var window = host.TopLevel;
        var menu = new NativeMenu();
        menu.Items.Add(BuildFileMenu(window));
        menu.Items.Add(BuildEditMenu());
        menu.Items.Add(BuildViewMenu(window));
        menu.Items.Add(BuildHelpMenu(host));
        menuBar.Menu = menu;
    }

    private static MainViewModel? Vm => App.MainVm;

    private static NativeMenuItem Item(string text, Action click, string? gesture = null)
    {
        var item = new NativeMenuItem(text, click);
        if (!string.IsNullOrEmpty(gesture)) item.Gesture = gesture;
        return item;
    }

    private static NativeMenuItem BuildFileMenu(Window? window)
    {
        var menu = new NativeMenu();
        menu.Items.Add(Item("新建会话", () => Vm?.NewSession(), "Ctrl + Shift + N"));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("设置...", () => Vm?.OpenSettings(), "Ctrl + ,"));
        menu.Items.Add(Item("切换深色 / 浅色主题", () => Vm?.CycleTheme()));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("退出", () => window?.Close(), "Alt + F4"));
        return new NativeMenuItem("文件(F)") { Submenu = menu };
    }

    private static NativeMenuItem BuildEditMenu()
    {
        var menu = new NativeMenu();
        menu.Items.Add(Item("撤销", () => Vm?.EditUndo(), "Ctrl + Z"));
        menu.Items.Add(Item("恢复", () => Vm?.EditRedo(), "Ctrl + Y"));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("剪切", () => Vm?.EditCut(), "Ctrl + X"));
        menu.Items.Add(Item("复制", () => Vm?.EditCopy(), "Ctrl + C"));
        menu.Items.Add(Item("粘贴", () => Vm?.EditPaste(), "Ctrl + V"));
        return new NativeMenuItem("编辑(E)") { Submenu = menu };
    }

    private static NativeMenuItem BuildViewMenu(Window? window)
    {
        var menu = new NativeMenu();
        menu.Items.Add(Item("全屏", () => Vm?.ToggleFullscreen(window), "F11"));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("放大", () => Vm?.ZoomIn(), "Ctrl + ="));
        menu.Items.Add(Item("缩小", () => Vm?.ZoomOut(), "Ctrl + -"));
        menu.Items.Add(Item("重置缩放", () => Vm?.ZoomReset(), "Ctrl + NumPad0"));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("最大化 / 还原", () => window?.ToggleMaximize()));
        return new NativeMenuItem("查看(V)") { Submenu = menu };
    }

    private static NativeMenuItem BuildHelpMenu(UIHost host)
    {
        var menu = new NativeMenu();
        menu.Items.Add(Item("显示更新日志", () => Vm?.OpenUrl("https://github.com/anomalyco/opencode/releases")));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("切换开发人员工具", () => host.EnableDevTools(new UIDevToolsOptions()), "Ctrl + Shift + I"));
        menu.Items.Add(Item("报告问题", () => Vm?.OpenUrl("https://github.com/anomalyco/opencode/issues"), "Ctrl + K Ctrl + R"));
        menu.Items.Add(Item("帮助文档", () => Vm?.OpenUrl("https://opencode.ai/docs")));
        menu.Items.Add(Item("联系我们", () => Vm?.OpenUrl("https://opencode.ai")));
        menu.Items.Add(Item("在文件夹中打开日志", () => Vm?.OpenLogFolder()));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(Item("检查更新...", () => Vm?.CheckForUpdates()));
        menu.Items.Add(NativeMenuItem.Separator());
        var about = Item("关于", () => Vm?.OpenSwitcherSetting("about"));
        about.Role = NativeMenuItemRole.About;
        menu.Items.Add(about);
        return new NativeMenuItem("帮助(H)") { Submenu = menu };
    }
}
