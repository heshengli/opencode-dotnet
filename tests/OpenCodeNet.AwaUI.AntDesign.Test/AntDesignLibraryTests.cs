using OpenCodeNet.AwaUI.AntDesign;

namespace OpenCodeNet.Tests;

public sealed class AntDesignLibraryTests
{
    [Fact]
    public void TokenStylesheet_DefinesAntDesignPaletteAndDarkVariant()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var css = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Styles", "antd-tokens.css"));

        Assert.Contains("--ant-color-primary: #1677ff", css);
        Assert.Contains("--ant-color-success:", css);
        Assert.Contains("--ant-color-error:", css);
        Assert.Contains("--ant-border-radius-base:", css);
        Assert.Contains("--ant-control-height:", css);
        Assert.Contains("[data-antd-theme=\"dark\"]", css);
    }

    [Fact]
    public void TokenStylesheet_AlignsWithAntDesign6SemanticTokens()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var css = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Styles", "antd-tokens.css"));

        // Ant Design 6 纯 CSS 变量 + 语义化 Alias Token + 预设色板 + 动效体系
        foreach (var token in new[]
        {
            "--ant-color-bg-mask:", "--ant-color-bg-spotlight:", "--ant-box-shadow-tertiary:",
            "--ant-font-family-code:", "--ant-color-text-description:", "--ant-color-text-placeholder:",
            "--ant-control-item-bg-active:", "--ant-border-radius-outer:", "--ant-motion-duration-fast:",
            "--ant-blue:", "--ant-purple:", "--ant-gold:", "--ant-size-step:",
        })
            Assert.Contains(token, css);
    }

    [Fact]
    public void ComponentLibrary_ContainsCompleteComponentSet()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var componentsDir = Path.Combine(repoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Components");
        var names = Directory.GetFiles(componentsDir, "*.awaui")
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet();

        Assert.Equal(17, names.Count);
        foreach (var expected in new[]
        {
            "AntButton", "AntCard", "AntTag", "AntInput", "AntAlert", "AntDivider",
            "AntBadge", "AntSwitch", "AntEmpty", "AntProgress", "AntStatistic",
            "AntAvatar", "AntListItem", "AntSpace", "AntBreadcrumb", "AntDescriptionsItem", "AntTabs",
        })
        {
            Assert.Contains(expected, names);
            Assert.True(File.Exists(Path.Combine(componentsDir, expected + ".awaui.css")), $"{expected} 缺少配套样式");
        }
    }

    [Fact]
    public void AntDesignX_ContainsAIScenarioComponents()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var xDir = Path.Combine(repoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Components", "X");
        var names = Directory.GetFiles(xDir, "*.awaui")
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet();

        Assert.Equal(15, names.Count);
        foreach (var expected in new[]
        {
            "XBubble", "XConversations", "XWelcome", "XPrompts", "XThink", "XThoughtChain",
            "XSender", "XSuggestion", "XAttachments", "XActions", "XFileCard",
            "XSources", "XNotification", "XCodeHighlighter", "XActivity",
        })
        {
            Assert.Contains(expected, names);
            Assert.True(File.Exists(Path.Combine(xDir, expected + ".awaui.css")), $"{expected} 缺少配套样式");
        }
    }

    [Fact]
    public void DesktopMainConversation_UsesAntDesignXComponents()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var componentsDir = Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "Components");

        var timeline = File.ReadAllText(Path.Combine(componentsDir, "TimelineView.awaui"));
        Assert.Contains("XWelcome", timeline);
        Assert.Contains("XPrompts", timeline);
        Assert.Contains("XBubble", timeline);

        var composer = File.ReadAllText(Path.Combine(componentsDir, "ComposerBar.awaui"));
        Assert.Contains("XSender", composer);
        Assert.Contains("TwoRow=\"true\"", composer);
        Assert.Contains("OnOpenModelPicker", composer);

        var picker = File.ReadAllText(Path.Combine(componentsDir, "ModelPickerOverlay.awaui"));
        Assert.Contains("picker-search", picker);
        Assert.Contains("picker-effort", picker);

        var vm = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "ViewModels", "MainViewModel.cs"));
        Assert.Contains("ConnectedProviders", vm);
        Assert.Contains("ModelPickerGroups", vm);
        Assert.Contains("SelectPickerEntry", vm);
        Assert.Contains("SaveAndApplyModelConfig()", vm);

        var catalog = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "ThemeCatalog.cs"));
        Assert.Contains("\"vscode\"", catalog);
        Assert.Contains("\"tokyonight\"", catalog);
        Assert.Contains("\"rose-pine\"", catalog);
        Assert.Contains("TokensFor", catalog);

        var appearance = File.ReadAllText(Path.Combine(componentsDir, "AppearancePanel.awaui"));
        Assert.Contains("appearance.colorScheme", appearance);
        Assert.Contains("OpenThemePicker", appearance);

        var menu = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "WindowMenu.cs"));
        Assert.Contains("文件(F)", menu);
        Assert.Contains("编辑(E)", menu);
        Assert.Contains("查看(V)", menu);
        Assert.Contains("帮助(H)", menu);
        Assert.Contains("MenuGroupSpec", menu);
        Assert.Contains("BuildGroups", menu);

        // 自绘无边框标题栏（主题全部受控）
        var chrome = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "WindowChrome.cs"));
        Assert.Contains("WindowHitTestKind", chrome);
        var titleBar = File.ReadAllText(Path.Combine(componentsDir, "TitleBar.awaui"));
        Assert.Contains("titlebar-controls", titleBar);
        Assert.Contains("titlebar-menus", titleBar);
        Assert.Contains("−", titleBar); // 细线最小化/最大化/关闭
        var titleBarCss = File.ReadAllText(Path.Combine(componentsDir, "TitleBar.awaui.css"));
        Assert.Contains("text-align: center", titleBarCss); // 图标水平居中
        Assert.Contains("padding-top: 10px", titleBarCss); // 图标垂直居中

        // 系统托盘：关闭隐藏窗体、托盘恢复、退出系统才真关闭
        var tray = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "SystemTray.cs"));
        Assert.Contains("Shell_NotifyIconW", tray);
        Assert.Contains("NIM_SETVERSION", tray);
        Assert.Contains("TaskbarCreated", tray);
        var progSource = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "Program.cs"));
        Assert.Contains("opencodenet-icon.ico", progSource);
        Assert.Contains("RegisterHotKey", tray);
        Assert.Contains("lParam.ToInt32() & 0xFFFF", tray); // VERSION_4 打包 lParam 取低字
        Assert.Contains("IDM_RECENT_BASE", tray);
        Assert.Contains("IDM_NEW_SESSION", tray);
        Assert.Contains("MenuDataProvider", tray);
        Assert.Contains("最近任务", tray);
        Assert.Contains("新对话", tray);
        var vmTray = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "ViewModels", "MainViewModel.cs"));
        Assert.Contains("Window?.Hide()", vmTray);
        Assert.Contains("WindowExit", vmTray);

        // 侧边栏会话列表无边框 + 选中高亮（原生 div，不用 AntButton）
        var sessionList = File.ReadAllText(Path.Combine(componentsDir, "SessionList.awaui"));
        Assert.Contains("SessionItemClass", sessionList);
        Assert.DoesNotContain("<Button", sessionList);
        var sessionListCss = File.ReadAllText(Path.Combine(componentsDir, "SessionList.awaui.css"));
        Assert.Contains(".session-item.active", sessionListCss);

        // 弹窗主题受控（打开弹窗后重应用主题）+ AntD 入口移到帮助菜单 + 画廊遮罩
        Assert.Contains("_showSettings.Value = true;\n        ApplyTheme();", vmTray);
        var menuSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "WindowMenu.cs"));
        Assert.Contains("Ant Design 组件库", menuSrc);
        Assert.Contains("OpenAntDesignGallery", menuSrc);
        var galleryCss = File.ReadAllText(Path.Combine(componentsDir, "AntDesignGallery.awaui.css"));
        Assert.Contains(".antd-gallery-overlay", galleryCss);

        // 移除顶部品牌 TopBar，入口迁至菜单；侧边栏 Trae 风格 + OpenCode 账号入口
        Assert.False(File.Exists(Path.Combine(componentsDir, "TopBar.awaui")));
        var mainPage = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "Views", "MainPage.awaui"));
        Assert.DoesNotContain("<TopBar", mainPage);
        Assert.Contains("命令面板", menuSrc);
        Assert.Contains("刷新会话", menuSrc);
        var sidebar = File.ReadAllText(Path.Combine(componentsDir, "SidebarPanel.awaui"));
        Assert.Contains("side-new-task", sidebar);
        Assert.Contains("side-account-menu", sidebar);
        Assert.Contains("OpenAccountSettings", sidebar);
        Assert.Contains("AccountPlanLabel", vmTray);

        // 会话/项目 ⋮ 操作菜单（对齐 Trae）
        Assert.Contains("ToggleSessionMenu", vmTray);
        Assert.Contains("ToggleProjectMenu", vmTray);
        Assert.Contains("BuildSessionMenuItems", vmTray);
        Assert.Contains("BuildProjectMenuItems", vmTray);
        var sessionListSrc = File.ReadAllText(Path.Combine(componentsDir, "SessionList.awaui"));
        Assert.Contains("side-menu-trigger", sessionListSrc);
        Assert.Contains("WorkspaceProjectName", sessionListSrc);
        var settingsSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "DesktopSettings.cs"));
        Assert.Contains("PinnedSessions", settingsSrc);
        Assert.Contains("ArchivedSessions", settingsSrc);

        // 设备码登录浏览器打开：补全相对验证 URL + 多级回退 + 常驻验证码/链接
        var freeClient = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "Services", "OpenCodeFreeClient.cs"));
        Assert.Contains("https://opencode.ai\" + verificationUrl", freeClient);
        Assert.Contains("cmd.exe", vmTray);
        Assert.Contains("_deviceVerifyUrl", vmTray);
        var connectDlg = File.ReadAllText(Path.Combine(componentsDir, "ConnectDialog.awaui"));
        Assert.Contains("OpenDeviceBrowser", connectDlg);
        Assert.Contains("CopyDeviceVerify", connectDlg);

        // 终端关闭按钮 + 简洁单行会话列表
        var terminal = File.ReadAllText(Path.Combine(componentsDir, "TerminalPanel.awaui"));
        Assert.Contains("terminal-close", terminal);
        Assert.Contains("Vm.ToggleTerminal", terminal);
        Assert.DoesNotContain("session-mode", sessionListSrc);
        Assert.DoesNotContain("session-meta", sessionListSrc);
        Assert.DoesNotContain("Vm.Layout == \"tabs\"", sessionListSrc); // 垂直单列，无平铺
        Assert.Contains("group.projects", sessionListSrc);
        Assert.Contains("group.tasks", sessionListSrc);
        Assert.Contains("ContextMenuStyle", sidebar);
        Assert.Contains("_contextMenuTop", vmTray);
        var quickStart = sidebar.IndexOf("side-quick");
        var quickEnd = sidebar.IndexOf("<SessionList", quickStart);
        var quickBlock = sidebar[quickStart..quickEnd];
        Assert.DoesNotContain("OpenAccountSettings", quickBlock); // 移除侧边栏快捷入口
        Assert.DoesNotContain("Vm.ToggleTerminal", quickBlock);

        var settingsOverlay = File.ReadAllText(Path.Combine(componentsDir, "SettingsOverlay.awaui"));
        Assert.Contains("settings-nav-icon", settingsOverlay);
        Assert.Contains("SettingsTabIcon", settingsOverlay);
        var vmSource = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "ViewModels", "MainViewModel.cs"));
        Assert.Contains("SettingsTabIcon", vmSource);

        // 完整富文本 Markdown 与思考过程默认折叠
        var xDir = Path.Combine(repoRoot, "src", "OpenCodeNet.AwaUI.AntDesign", "Components", "X");
        var think = File.ReadAllText(Path.Combine(xDir, "XThink.awaui"));
        Assert.Contains("new(false)", think); // 默认折叠
        Assert.Contains("_expanded.Value", think);
        var bubble = File.ReadAllText(Path.Combine(xDir, "XBubble.awaui"));
        Assert.Contains("XThink", bubble);
        Assert.Contains("XActivity", bubble);
        Assert.Contains("ant-x-user-bubble", bubble);
        Assert.Contains("ant-x-chat-icon", bubble);
        Assert.Contains("block.Spans", bubble);
        Assert.Contains("block.Language", bubble);
        var activity = File.ReadAllText(Path.Combine(xDir, "XActivity.awaui"));
        Assert.Contains("_expanded", activity);

        // 品牌图标与 OpenCodeNet 水印
        var timelineSrc = File.ReadAllText(Path.Combine(componentsDir, "TimelineView.awaui"));
        Assert.Contains("OpenCodeNet", timelineSrc);
        Assert.Contains("Assets/opencodenet-icon.png", timelineSrc);
        var titleBarSrc = File.ReadAllText(Path.Combine(componentsDir, "TitleBar.awaui"));
        Assert.Contains("Assets/opencodenet-icon.png", titleBarSrc);
        Assert.True(File.Exists(Path.Combine(componentsDir, "..", "Assets", "opencodenet-icon.png")));

        // 版本号单一来源：VERSION 三段式 vMAJOR.MINOR.PATCH
        var versionFile = Path.Combine(repoRoot, "VERSION");
        Assert.True(File.Exists(versionFile));
        var version = File.ReadAllText(versionFile).Trim();
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
        var readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
        Assert.Contains("v" + version, readme);
    }

    [Fact]
    public void ThemeConstants_AreStable()
    {
        Assert.Equal("data-antd-theme", AntDesignTheme.ThemeAttribute);
        Assert.Equal("dark", AntDesignTheme.DarkValue);
        Assert.Equal("light", AntDesignTheme.LightValue);
    }
}
