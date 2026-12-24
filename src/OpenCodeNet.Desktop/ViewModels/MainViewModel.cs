using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using OpenCodeNet.AwaUI.AntDesign.Components.X;
using OpenCodeNet.Client;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Desktop.Services;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Desktop.ViewModels;

public sealed class MainViewModel
{
    public readonly State<string> _draft = new("");
    public readonly State<string> _status = new("status.initializing");
    public readonly State<string> _model = new("");
    public readonly State<string> _workspace = new("");
    public readonly State<string> _sessionId = new("");
    public readonly State<bool> _busy = new(false);
    public readonly State<AgentKind> _mode = new(AgentKind.Build);
    public readonly State<List<ChatLine>> _lines = new([]);
    public readonly State<List<SessionSummary>> _sessions = new([]);
    public readonly State<PermissionRequest?> _pendingPermission = new((PermissionRequest?)null);

    public SessionStore? _store;
    public AgentLoop? _loop;
    private ToolRegistry? _tools;
    public Session? _session;
    public string? _agentsMd;
    public string? _systemPrompt;
    public HttpClient? _http;
    public string _modelName = "";
    public TaskCompletionSource<PermissionDecision>? _permissionTcs;
    public CancellationTokenSource? _runCts;
    public string? _streamingLineId;

    public readonly IReadOnlyList<string> _settingsTabs =
    [
        "preferences", "permissions", "appearance", "notifications", "shortcuts", "providers", "models", "extensions", "projects",
        "workspaces", "servers", "pairing", "browser", "experiments", "about",
    ];

    public readonly State<List<SavedPermissionRule>> _permissionRules = new([]);
    public readonly State<string> _permTool = new("");
    public readonly State<string> _permPattern = new("");
    public readonly State<string> _permBehavior = new("allow");
    public PermissionRuleStore? _permissionRuleStore;
    public OpenCodeAccountStore? _accountStore;
    public ProviderCredentialStore? _credentialStore;
    public OpenCodeFreeClient? _openCodeClient;
    public readonly State<OpenCodeAccount> _account = new(new OpenCodeAccount());
    public readonly State<List<OpenCodeModelInfo>> _freeModels = new([]);
    public readonly State<string> _deviceLoginStatus = new("");
    public readonly State<string> _accountKeyInput = new("");
    private DeviceCodeResult? _deviceLogin;
    private SessionRunCoordinator _coordinator;
    public DesktopSettings _settings = new();

    public readonly State<bool> _showSettings = new(false);
    public readonly State<string> _settingsTab = new("preferences");
    public readonly State<string> _settingsSearch = new("");
    // 通用偏好补全
    public readonly State<int> _fontSize = new(14);
    public readonly State<string> _sidebarSort = new("recent");
    public readonly State<bool> _reduceMotion = new(false);
    public readonly State<bool> _smoothTimeline = new(true);
    public readonly State<bool> _scrollToBottomOnSubmit = new(true);
    public readonly State<bool> _wrapCodeBlocks = new(true);
    public readonly State<bool> _fileLinks = new(true);
    public readonly State<bool> _showTimestamps = new(false);
    public readonly State<bool> _sounds = new(true);
    public readonly State<bool> _keepBackgroundService = new(false);
    public readonly State<bool> _closeToTray = new(false);
    public readonly State<bool> _autoCheckUpdates = new(true);
    public readonly State<bool> _spellCheck = new(false);
    public readonly State<bool> _terminalOptionAsMeta = new(false);
    public readonly State<bool> _pinchZoom = new(true);

    public readonly State<bool> _showAntDesignGallery = new(false);
    public readonly State<string> _antDesignGalleryTab = new("antd");
    public readonly State<bool> _showConnectDialog = new(false);
    public readonly State<string> _connectTarget = new("opencode");
    public readonly State<bool> _connectUseKey = new(false);
    public readonly State<string> _providerKeyInput = new("");
    public readonly State<string> _modelSearch = new("");
    public readonly State<string> _titleGenerationModel = new("auto");
    public readonly State<bool> _freeGroupExpanded = new(true);
    public readonly State<bool> _connectionConfigExpanded = new(false);
    public readonly State<bool> _showModelPicker = new(false);
    public readonly State<string> _effort = new("high");
    public readonly State<bool> _showIntegrations = new(false);
    public readonly State<string> _integrationSearch = new("");
    public readonly State<HashSet<string>> _disabledModels = new([]);
    public readonly State<bool> _showSwitcher = new(false);
    public readonly State<string> _switcherQuery = new("");
    public readonly State<string> _switcherTab = new("all");
    public readonly State<string> _theme = new("dark");
    public readonly State<string> _colorScheme = new("dark");
    public readonly State<string> _themePalette = new("vscode");
    public readonly State<bool> _showThemePicker = new(false);
    public readonly State<string> _themeSearch = new("");
    public readonly State<string> _layout = new("sidebar");
    public readonly State<string> _language = new("zh-CN");
    public readonly State<string> _newSessionLocation = new("current-project");
    public readonly State<string> _worktree = new("default");
    public readonly State<bool> _autoAcceptPermissions = new(false);
    public readonly State<string> _followUp = new("steer");
    public readonly State<bool> _serverMode = new(false);
    public readonly State<string> _serverUrl = new("http://127.0.0.1:4096");
    public readonly State<int> _queuedCount = new(0);

    public readonly IReadOnlyList<ProviderPreset> _providers = ProviderCatalog.All;
    public readonly State<string> _providerId = new("custom");
    public readonly State<string> _baseUrl = new("https://api.openai.com/v1");
    public readonly State<string> _modelNameText = new("");
    public readonly State<string> _apiKeyEnv = new("OPENAI_API_KEY");
    public readonly State<string> _temperature = new("0.2");
    public readonly State<int> _maxSteps = new(30);
    public readonly State<string> _modelStatus = new("");
    public readonly State<string> _testResult = new("");
    public readonly State<bool> _showTerminal = new(false);
    public readonly State<string> _terminalCommand = new("");
    public readonly State<List<TerminalLine>> _terminalLines = new([]);
    public readonly State<bool> _terminalRunning = new(false);
    private readonly TerminalRunner _terminalRunner = new();
    private CancellationTokenSource? _terminalCts;
    private OpenCodeClient? _client;

    public readonly Action<string> _applyTheme;
    public readonly Func<AwAUI.Platform.Clipboard?> _clipboardProvider;
    public readonly Func<AwAUI.UI.Window?> _windowProvider;

    public MainViewModel(
        Action<string> applyTheme,
        Func<AwAUI.Platform.Clipboard?>? clipboardProvider = null,
        Func<AwAUI.UI.Window?>? windowProvider = null)
    {
        _applyTheme = applyTheme;
        _clipboardProvider = clipboardProvider ?? (() => null);
        _windowProvider = windowProvider ?? (() => null);
        _coordinator = new SessionRunCoordinator(HandleRunRequestAsync);
        _status.Value = T("status.initializing");
    }

    public State<string> Draft => _draft;
    public string Status => _status.Value;
    public string Model => _model.Value;
    public string Workspace => _workspace.Value;
    public string WorkspaceFolder => string.IsNullOrWhiteSpace(_workspace.Value)
        ? ""
        : Path.GetFileName(_workspace.Value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    public string SessionId => _sessionId.Value;
    public bool Busy => _busy.Value;
    public AgentKind Mode => _mode.Value;
    public IReadOnlyList<ChatLine> Lines => _lines.Value;
    public IReadOnlyList<SessionSummary> Sessions => _sessions.Value;
    // 会话/项目操作菜单（对齐 Trae：⋮ 上下文菜单）
    public readonly State<string?> _sessionMenuId = new((string?)null);
    public readonly State<bool> _showProjectMenu = new(false);
    public readonly State<string> _renameDraft = new("");
    private string? _renameTargetId;
    public string? SessionMenuId => _sessionMenuId.Value;
    public bool ShowProjectMenu => _showProjectMenu.Value;
    public string RenameDraft => _renameDraft.Value;
    public State<string> RenameInput => _renameDraft;
    public IReadOnlyList<MenuItemSpec> SessionMenuItems => BuildSessionMenuItems(_sessionMenuId.Value);
    public IReadOnlyList<MenuItemSpec> ProjectMenuItems => BuildProjectMenuItems();
    public string WorkspaceProjectName => Path.GetFileName(_workspace.Value.TrimEnd(Path.DirectorySeparatorChar));
    public PermissionRequest? PendingPermission => _pendingPermission.Value;
    public bool ShowSettings => _showSettings.Value;
    public string SettingsTab => _settingsTab.Value;
    public string Theme => _theme.Value;
    public string ColorScheme => _colorScheme.Value;
    public string ThemePalette => _themePalette.Value;
    public string ThemePaletteLabel => ThemeCatalog.Get(_themePalette.Value).Name;
    public string ColorSchemeLabel => _colorScheme.Value switch
    {
        "system" => T("appearance.system"),
        "light" => T("appearance.light"),
        _ => T("appearance.dark"),
    };
    public string ColorSchemeSystemClass => _colorScheme.Value == "system" ? "scheme-btn selected" : "scheme-btn";
    public string ColorSchemeLightClass => _colorScheme.Value == "light" ? "scheme-btn selected" : "scheme-btn";
    public string ColorSchemeDarkClass => _colorScheme.Value == "dark" ? "scheme-btn selected" : "scheme-btn";
    public bool ShowThemePicker => _showThemePicker.Value;
    public State<string> ThemeSearch => _themeSearch;
    public IReadOnlyList<ThemePalette> FilteredThemePalettes
    {
        get
        {
            var q = _themeSearch.Value.Trim();
            return string.IsNullOrEmpty(q)
                ? ThemeCatalog.All
                : ThemeCatalog.All.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }
    public string ThemePaletteClass(string id) =>
        _themePalette.Value == id ? "theme-opt selected" : "theme-opt";
    public string Layout => _layout.Value;
    public string Language => _language.Value;
    public string NewSessionLocation => _newSessionLocation.Value;
    public string Worktree => _worktree.Value;
    public bool AutoAcceptPermissions => _autoAcceptPermissions.Value;
    public string FollowUp => _followUp.Value;
    public bool ServerMode => _serverMode.Value;
    public State<string> ServerUrl => _serverUrl;
    public int QueuedCount => _queuedCount.Value;
    public string ProviderId => _providerId.Value;
    public State<string> BaseUrl => _baseUrl;
    public State<string> ModelNameText => _modelNameText;
    public State<string> ApiKeyEnv => _apiKeyEnv;
    public State<string> Temperature => _temperature;
    public int MaxSteps => _maxSteps.Value;
    public string ModelStatus => _modelStatus.Value;
    public string TestResult => _testResult.Value;
    public bool ShowTerminal => _showTerminal.Value;
    public State<string> TerminalCommand => _terminalCommand;
    public IReadOnlyList<TerminalLine> TerminalLines => _terminalLines.Value;
    public bool TerminalRunning => _terminalRunning.Value;
    public string TerminalRunLabel => _terminalRunning.Value ? T("terminal.runActive") : T("terminal.run");
    public string TerminalPlaceholder => T("terminal.placeholder");
    public string TerminalPrompt => Path.GetFileName(_workspace.Value.TrimEnd(Path.DirectorySeparatorChar)) + " ❯";
    public IReadOnlyList<string> SettingsTabs => _settingsTabs;
    public State<string> SettingsSearch => _settingsSearch;
    public IReadOnlyList<string> FilteredSettingsTabs => _settingsTabs
        .Where(t => SwitcherCatalog.Matches(_settingsSearch.Value, t, T("settings.tab." + t), t))
        .ToList();
    public bool ShowAntDesignGallery => _showAntDesignGallery.Value;
    public string AntDesignGalleryTab => _antDesignGalleryTab.Value;
    public bool ShowConnectDialog => _showConnectDialog.Value;
    public string ConnectTarget => _connectTarget.Value;
    public bool ConnectUseKey => _connectUseKey.Value;
    public string ConnectTargetTitle => ConnectTarget == "opencode" ? "OpenCode" : ProviderCatalog.Get(ConnectTarget).DisplayName;
    public bool IsOpenCodeConnectTarget => ConnectTarget == "opencode";
    public State<string> ProviderKeyInput => _providerKeyInput;
    public string ConnectKeyLabel => Tf("connect.apiKeyLabel", ConnectTargetTitle);
    public string ConnectLeadText =>
        ConnectTargetTitle == "OpenCode" ? T("connect.lead") : Tf("connect.providerLead", ConnectTargetTitle);
    public IReadOnlyList<HotProvider> PopularProviders => ProviderCatalog.Popular;

    public void OpenConnectDialog(string target)
    {
        _connectTarget.Value = target;
        _connectUseKey.Value = false;
        _providerKeyInput.Value = "";
        _deviceLoginStatus.Value = "";
        CloseAccountMenu();
        _showConnectDialog.Value = true;
        ApplyTheme();
    }

    /// <summary>为需要 API Key 的供应商保存密钥并直接应用（对齐 OpenCode 连接 DeepSeek 流程）。</summary>
    public void ConnectProviderWithApiKey()
    {
        var key = _providerKeyInput.Value.Trim();
        if (key.Length == 0)
        {
            _deviceLoginStatus.Value = T("account.keyRequired");
            return;
        }
        var preset = ProviderCatalog.Get(_connectTarget.Value);
        _credentialStore?.Save(preset.Id, key);
        _providerKeyInput.Value = "";
        _showConnectDialog.Value = false;
        SelectProvider(preset.Id);
        SaveAndApplyModelConfig();
        _status.Value = Tf("status.providerConnected", preset.DisplayName);
    }

    public void SubmitConnectKey()
    {
        if (IsOpenCodeConnectTarget) ConnectWithApiKey();
        else ConnectProviderWithApiKey();
    }

    public void CloseConnectDialog() => _showConnectDialog.Value = false;
    public void SwitchConnectToKey() => _connectUseKey.Value = true;
    public void SwitchConnectToLogin() => _connectUseKey.Value = false;

    public bool ShowIntegrations => _showIntegrations.Value;
    public State<string> IntegrationSearch => _integrationSearch;
    public IReadOnlyList<string> FilteredIntegrations
    {
        get
        {
            var q = _integrationSearch.Value.Trim();
            var list = ProviderCatalog.Integrations;
            return string.IsNullOrEmpty(q)
                ? list
                : list.Where(x => x.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }
    public void OpenIntegrations() { _integrationSearch.Value = ""; _showIntegrations.Value = true; ApplyTheme(); }
    public void CloseIntegrations() => _showIntegrations.Value = false;
    public void SelectIntegration(string name)
    {
        _showIntegrations.Value = false;
        var id = name.ToLowerInvariant().Replace(" ", "-").Replace("(", "").Replace(")", "");
        var preset = ProviderCatalog.All.FirstOrDefault(p =>
            p.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (preset is not null)
        {
            // 对齐 OpenCode：点击集成目录中有内置预设的供应商，打开连接对话框输入 API 密钥
            OpenConnectDialog(preset.Id);
        }
        else
        {
            // 未内置预设的集成：带入自定义配置页
            SelectProvider("custom");
            SelectSettingsTab("models");
            _status.Value = Tf("status.modelSelected", name);
        }
    }

    public void OpenConnectDialogForCurrent()
    {
        if (_providerId.Value == "opencode-free" || _providerId.Value == "custom")
            OpenConnectDialog("opencode");
        else
            SelectSettingsTab("models");
    }

    public string ProviderIcon(string label) => label switch
    {
        var s when s.Contains("CodeBuddy", StringComparison.OrdinalIgnoreCase) => "✦",
        var s when s.Contains("OpenCode", StringComparison.OrdinalIgnoreCase) => "▣",
        var s when s.Contains("OpenAI", StringComparison.OrdinalIgnoreCase) => "◉",
        var s when s.Contains("DeepSeek", StringComparison.OrdinalIgnoreCase) => "◈",
        var s when s.Contains("Qwen", StringComparison.OrdinalIgnoreCase) => "✦",
        var s when s.Contains("GLM", StringComparison.OrdinalIgnoreCase) => "✳",
        var s when s.Contains("Moonshot", StringComparison.OrdinalIgnoreCase) => "◐",
        var s when s.Contains("Ollama", StringComparison.OrdinalIgnoreCase) => "⬡",
        _ => "▤",
    };
    public IReadOnlyList<string> GalleryTabs { get; } = ["antd", "x"];
    public string GalleryTabLabel(string tab) => tab == "x" ? "Ant Design X" : "Ant Design 6";
    public string GalleryTabClass(string tab) => _antDesignGalleryTab.Value == tab ? "antd-gallery-tab selected" : "antd-gallery-tab";
    public void SelectAntDesignGalleryTab(string tab) => _antDesignGalleryTab.Value = tab;
    public void OpenAntDesignGallery() { _showAntDesignGallery.Value = true; ApplyTheme(); }
    public void CloseAntDesignGallery() => _showAntDesignGallery.Value = false;
    public bool ShowSwitcher => _showSwitcher.Value;
    public State<string> SwitcherQuery => _switcherQuery;
    public string SwitcherTab => _switcherTab.Value;
    public IReadOnlyList<string> SwitcherTabs { get; } = ["all", "commands", "sessions", "settings"];
    public IReadOnlyList<SwitcherCommand> SwitcherCommands => SwitcherCatalog.FilterCommands(_switcherQuery.Value);
    public IReadOnlyList<SessionSummary> SwitcherSessions => _sessions.Value
        .Where(s => SwitcherCatalog.Matches(_switcherQuery.Value, s.Title, s.Id))
        .ToList();
    public IReadOnlyList<string> SwitcherSettings => _settingsTabs
        .Where(t => SwitcherCatalog.Matches(_switcherQuery.Value, t, T("settings.tab." + t)))
        .ToList();
    public bool SwitcherHasResults => SwitcherTab switch
    {
        "commands" => SwitcherCommands.Count > 0,
        "sessions" => SwitcherSessions.Count > 0,
        "settings" => SwitcherSettings.Count > 0,
        _ => SwitcherCommands.Count > 0 || SwitcherSessions.Count > 0 || SwitcherSettings.Count > 0,
    };
    public int FontSize => _fontSize.Value;
    public string FontSizeLabel => _fontSize.Value + " px";
    public string SidebarSortLabel => _sidebarSort.Value == "manual" ? T("label.manualSort") : T("label.recentSort");
    public bool ReduceMotion => _reduceMotion.Value;
    public bool SmoothTimeline => _smoothTimeline.Value;
    public bool ScrollToBottomOnSubmit => _scrollToBottomOnSubmit.Value;
    public bool WrapCodeBlocks => _wrapCodeBlocks.Value;
    public bool FileLinks => _fileLinks.Value;
    public bool ShowTimestamps => _showTimestamps.Value;
    public bool Sounds => _sounds.Value;
    public bool KeepBackgroundService => _keepBackgroundService.Value;
    public bool CloseToTray => _closeToTray.Value;
    public bool AutoCheckUpdates => _autoCheckUpdates.Value;
    public bool SpellCheck => _spellCheck.Value;
    public bool TerminalOptionAsMeta => _terminalOptionAsMeta.Value;
    public bool PinchZoom => _pinchZoom.Value;

    public IReadOnlyList<string> ShortcutSections => ShortcutCatalog.Sections;
    public IReadOnlyList<ShortcutEntry> ShortcutsBySection(string section) => ShortcutCatalog.BySection(section);
    public IReadOnlyList<ProviderPreset> Providers => _providers;
    public IReadOnlyList<string> ProviderModels => ProviderCatalog.Get(_providerId.Value).Models;

    public string T(string key) => UiText.Get(_language.Value, key);

    public string Tf(string key, params object[] args) => UiText.Format(_language.Value, key, args);

    public bool HasPendingPermission => _pendingPermission.Value is not null;

    public string PendingPermissionTitle => _pendingPermission.Value?.ToolName ?? "";

    public string PendingPermissionDetail => _pendingPermission.Value is null
        ? ""
        : $"{_pendingPermission.Value.Fingerprint}（{(_pendingPermission.Value.IsReadOnly ? T("label.readOnly") : T("label.writable"))}）";

    public string ModeLabel => _mode.Value == AgentKind.Plan
        ? $"PLAN · {T("label.readOnly")}"
        : $"BUILD · {T("label.writable")}";

    public string SendLabel => _busy.Value ? T("action.running") : T("action.send");

    public string ModeShort(AgentKind kind) => kind == AgentKind.Plan ? "PLAN" : "BUILD";

    public string SessionTitle(string title) => string.IsNullOrWhiteSpace(title) ? T("label.untitledSession") : title;
    public string SessionPinMark(string id) => IsPinned(id) ? "📌" : "";
    public string SessionItemClass(string id) =>
        _sessionId.Value == id ? "session-item active" : "session-item";
    public string SessionTabClass(string id) =>
        _sessionId.Value == id ? "session-tab active" : "session-tab";

    // ===== 会话 / 项目操作菜单（对齐 Trae 图1/图2）=====
    private bool IsPinned(string id) => _settings.PinnedSessions.Contains(id);
    public bool IsSessionPinned(string id) => IsPinned(id);

    private IReadOnlyList<MenuItemSpec> BuildSessionMenuItems(string? id)
    {
        if (id is null) return [];
        var pinned = IsPinned(id);
        return
        [
            new(T("session.menu.rename"), null, false, () => BeginRenameSession(id!)),
            new(pinned ? T("session.menu.unpin") : T("session.menu.pin"), null, false, () => TogglePinSession(id!)),
            new(T("session.menu.copy"), null, false, () => CopySession(id!)),
            new("", null, true, null),
            new(T("session.menu.openFolder"), null, false, OpenSessionFolder),
            new(T("session.menu.export"), null, false, () => ExportSessionById(id!)),
            new("", null, true, null),
            new(T("session.menu.archive"), null, false, () => ArchiveSession(id!)),
            new(T("session.menu.delete"), null, false, () => DeleteSession(id!)),
        ];
    }

    private IReadOnlyList<MenuItemSpec> BuildProjectMenuItems() =>
    [
        new(T("project.menu.newTask"), null, false, () => { CloseContextMenus(); NewSession(); }),
        new(T("project.menu.openFolder"), null, false, () => { CloseContextMenus(); OpenProjectFolder(); }),
        new(T("project.menu.settings"), null, false, () => { CloseContextMenus(); OpenSettings(); }),
        new("", null, true, null),
        new(T("project.menu.exportAll"), null, false, () => { CloseContextMenus(); ExportAllSessions(); }),
    ];

    public readonly State<int> _contextMenuTop = new(110);
    /// <summary>操作下拉菜单自适应定位（跟随点击的 ⋮ 按钮）。</summary>
    public string ContextMenuStyle => "top: " + _contextMenuTop.Value + "px;";

    public void ToggleSessionMenu(string id, int index = 0)
    {
        var next = _sessionMenuId.Value == id ? null : id;
        _sessionMenuId.Value = next;
        _showProjectMenu.Value = false;
        if (next is not null)
        {
            // 会话列表起始约 y=310，每项 34px；尽量贴近点击项，同时避免超出窗口底部
            _contextMenuTop.Value = Math.Clamp(305 + index * 34, 110, 470);
            ApplyTheme();
        }
    }
    public void ToggleProjectMenu()
    {
        _showProjectMenu.Value = !_showProjectMenu.Value;
        _sessionMenuId.Value = null;
        if (_showProjectMenu.Value)
        {
            _contextMenuTop.Value = 250;
            ApplyTheme();
        }
    }
    public void CloseContextMenus()
    {
        _sessionMenuId.Value = null;
        _showProjectMenu.Value = false;
    }
    public void InvokeSessionMenuItem(MenuItemSpec item)
    {
        CloseContextMenus();
        item.Click?.Invoke();
    }
    public void InvokeProjectMenuItem(MenuItemSpec item)
    {
        CloseContextMenus();
        item.Click?.Invoke();
    }
    public string ContextMenuItemClass(string label) =>
        label == T("session.menu.delete") ? "side-context-item danger" : "side-context-item";

    private void BeginRenameSession(string id)
    {
        var s = _sessions.Value.FirstOrDefault(x => x.Id == id);
        _renameTargetId = id;
        _renameDraft.Value = s?.Title ?? "";
        _sessionMenuId.Value = null;
        _showRenameDialog.Value = true;
        ApplyTheme();
    }
    public readonly State<bool> _showRenameDialog = new(false);
    public bool ShowRenameDialog => _showRenameDialog.Value;
    public void CloseRenameDialog() => _showRenameDialog.Value = false;

    public async Task RenameSessionAsync(string newTitle)
    {
        CloseRenameDialog();
        var id = _renameTargetId ?? _sessionId.Value;
        newTitle = newTitle.Trim();
        if (string.IsNullOrEmpty(newTitle) || _store is null) return;
        if (_serverMode.Value)
        {
            _status.Value = T("session.menu.renameServerUnsupported");
            return;
        }
        var s = await _store.LoadAsync(id);
        if (s is null) return;
        s.Title = newTitle;
        await _store.SaveAsync(s);
        if (_sessionId.Value == id && _session is not null) _session.Title = newTitle;
        RefreshSessions();
        _status.Value = T("session.menu.renamed");
    }
    public void RenameSession() => _ = RenameSessionAsync(_renameDraft.Value);

    private void TogglePinSession(string id)
    {
        if (_settings.PinnedSessions.Contains(id)) _settings.PinnedSessions.Remove(id);
        else _settings.PinnedSessions.Add(id);
        SaveSettings();
        RefreshSessions();
    }

    private void CopySession(string id)
    {
        if (_store is null) return;
        _ = Task.Run(async () =>
        {
            var s = await _store.LoadAsync(id);
            if (s is null) return;
            var text = string.Join("\n", s.Messages.Select(m => $"## {m.Role}\n{m.Content}"));
            await CopyTextToClipboard(text);
            _status.Value = T("session.menu.copied");
        });
    }

    private void OpenSessionFolder()
    {
        var dir = _store?.DirectoryPath ?? Path.Combine(_workspace.Value, ".opencode-net", "sessions");
        Directory.CreateDirectory(dir);
        OpenUrl(dir);
    }

    private void ExportSessionById(string id)
    {
        if (_store is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var s = await _store.LoadAsync(id);
                if (s is null) return;
                var dir = Path.Combine(_workspace.Value, ".opencode-net", "exports");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"session-{s.Id[..8]}.md");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"# {s.Title}");
                sb.AppendLine();
                foreach (var m in s.Messages)
                {
                    if (m.Role == ChatRole.System) continue;
                    sb.AppendLine($"## {m.Role}");
                    sb.AppendLine(m.Content ?? "");
                    sb.AppendLine();
                }
                File.WriteAllText(path, sb.ToString());
                _status.Value = Tf("slash.exportSaved", path);
            }
            catch (Exception ex) { _status.Value = Tf("status.settingsFailed", ex.Message); }
        });
    }

    private void ArchiveSession(string id)
    {
        if (!_settings.ArchivedSessions.Contains(id)) _settings.ArchivedSessions.Add(id);
        SaveSettings();
        RefreshSessions();
        _status.Value = T("session.menu.archived");
    }

    private void DeleteSession(string id)
    {
        if (_store is null)
        {
            _status.Value = T("session.menu.deleteUnsupported");
            return;
        }
        if (_store.Delete(id))
        {
            _settings.PinnedSessions.Remove(id);
            _settings.ArchivedSessions.Remove(id);
            SaveSettings();
            RefreshSessions();
            _status.Value = T("session.menu.deleted");
        }
    }

    public void OpenProjectFolder() => OpenUrl(_workspace.Value);

    private void ExportAllSessions()
    {
        if (_store is null) return;
        try
        {
            var dir = Path.Combine(_workspace.Value, ".opencode-net", "exports");
            Directory.CreateDirectory(dir);
            var count = 0;
            foreach (var s in _sessions.Value)
            {
                var full = _store.LoadAsync(s.Id).GetAwaiter().GetResult();
                if (full is null) continue;
                var path = Path.Combine(dir, $"session-{full.Id[..8]}.md");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"# {full.Title}");
                sb.AppendLine();
                foreach (var m in full.Messages)
                {
                    if (m.Role == ChatRole.System) continue;
                    sb.AppendLine($"## {m.Role}\n{m.Content}");
                }
                File.WriteAllText(path, sb.ToString());
                count++;
            }
            _status.Value = Tf("project.menu.exportedAll", count);
        }
        catch (Exception ex) { _status.Value = Tf("status.settingsFailed", ex.Message); }
    }

    public string LineClass(string role) => role switch
    {
        "user" => "line line-user",
        "assistant" => "line line-assistant",
        "tool" => "line line-tool",
        _ => "line line-system",
    };

    public string BubbleRole(string role) => role switch
    {
        "user" => "user",
        "tool" => "tool",
        "system" => "system",
        _ => "assistant",
    };

    /// <summary>助手消息角色标签（对齐 OpenCode 的 "Chat"）。</summary>
    public string BubbleChatLabel => T("bubble.chat");
    public string BubbleReferenceLabel => T("bubble.reference");
    public string BubbleThinkingLabel => T("bubble.thinking");
    public bool IsStreaming => _busy.Value && _streamingLineId is not null;

    public bool IsLineStreaming(ChatLine line) =>
        _busy.Value && _streamingLineId == line.Id && line.Blocks.Any(b => b.Kind == MarkdownBlockKind.Think);

    public void CopyLine(ChatLine line) => _ = CopyTextToClipboard(line.Text);

    private async Task CopyTextToClipboard(string text)
    {
        var clip = _clipboardProvider();
        if (clip is null || !clip.IsSupported) return;
        await clip.SetTextAsync(text);
        _status.Value = T("status.copied");
    }

    public void RetryLast()
    {
        var lastUser = _lines.Value.LastOrDefault(l => l.Role == "user");
        if (lastUser is not null) _draft.Value = lastUser.Text;
    }

    public string BubbleMeta(string role) => role switch
    {
        "user" => T("bubble.user"),
        "tool" => T("bubble.tool"),
        "system" => T("bubble.system"),
        _ => T("bubble.assistant"),
    };

    public string BubbleAvatar(string role) => role switch
    {
        "user" => "U",
        "tool" => "⚙",
        "system" => "i",
        _ => "A",
    };

    public string BubbleVariant(string role) => role == "assistant" ? "outlined" : "filled";

    public IReadOnlyList<XContentBlock> BubbleBlocks(ChatLine line)
    {
        if (line.Role == "assistant" && line.Blocks.Count > 0)
            return line.Blocks.Select(b => new XContentBlock(
                b.Kind.ToString().ToLowerInvariant(),
                b.Text,
                b.InlineSpans.Select(s => new XInlineSpan(
                    s.Text,
                    (XInlineKind)(int)s.Kind,
                    s.Href)).ToList(),
                b.Language,
                b.Indent,
                b.Checked,
                b.Level)).ToList();
        return [new XContentBlock("paragraph", line.Text)];
    }

    public void OnMarkdownSpanClick(XInlineSpan span)
    {
        if (!string.IsNullOrWhiteSpace(span.Href))
            OpenUrl(span.Href!);
    }

    public string BlockClass(MarkdownBlockKind kind) => kind switch
    {
        MarkdownBlockKind.Heading => "md-heading",
        MarkdownBlockKind.Bullet => "md-bullet",
        MarkdownBlockKind.Numbered => "md-numbered",
        MarkdownBlockKind.Code => "md-code",
        MarkdownBlockKind.Quote => "md-quote",
        MarkdownBlockKind.Table => "md-table",
        _ => "md-paragraph",
    };

    public string TerminalLineClass(TerminalLine line) => line.IsError ? "terminal-line error" : "terminal-line";

    public string SidebarClass => _layout.Value == "tabs" ? "sidebar sidebar-tabs" : "sidebar";

    public string ThemeLabel => _theme.Value == "dark" ? T("label.dark") : T("label.light");

    public string LayoutLabel => _layout.Value == "sidebar" ? T("label.sidebar") : T("label.tabs");

    public string LanguageLabel => UiText.LanguageLabel(_language.Value);

    public string NewSessionLocationLabel => _newSessionLocation.Value == "workspace-root"
        ? T("label.workspaceRoot")
        : T("label.currentProject");

    public string WorktreeLabel => _worktree.Value == "new-branch" ? T("label.newWorktree") : T("label.defaultWorktree");

    public string FollowUpLabel => _followUp.Value == "queue" ? T("label.queueMode") : T("label.steer");

    public string ToggleLabel(bool value) => value ? T("label.on") : T("label.off");

    public string ToggleClass(bool value) => value ? "toggle toggle-on" : "toggle toggle-off";

    public string SettingsTabClass(string tab) =>
        _settingsTab.Value == tab ? "settings-nav-item selected" : "settings-nav-item";

    public string SettingsTabLabel(string tab) => T("settings.tab." + tab);

    public string AboutVersion => Tf("about.version", AppVersion.Display);

    // 自绘标题栏窗口控制（对齐 OpenCode 无系统边框一体化窗体）
    public AwAUI.UI.Window? Window => _windowProvider();
    private AwAUI.UI.Window? MainWindow => Window;
    public void BeginDragMove() => Window?.BeginDragMove();
    public void TitleBarDrag() { CloseMenu(); BeginDragMove(); }
    public void WindowMinimize() { CloseMenu(); Window?.Minimize(); }
    public void WindowToggleMaximize() { CloseMenu(); Window?.ToggleMaximize(); }
    /// <summary>标题栏关闭按钮：隐藏到系统托盘，不真正退出（对齐 OpenCode 常驻托盘）。</summary>
    public void WindowClose() { CloseMenu(); Window?.Hide(); }
    /// <summary>托盘「打开界面」：恢复并显示主窗体。</summary>
    public void WindowRestore() { Window?.Show(); Window?.Activate(); }
    /// <summary>托盘「退出系统」：真正关闭应用。</summary>
    public void WindowExit() { CloseMenu(); Window?.Close(); }
    public void ToggleDevTools() => App.Host?.EnableDevTools(new AwAUI.UI.UIDevToolsOptions());

    // 自绘菜单栏状态
    public readonly State<int> _activeMenu = new(-1);
    public IReadOnlyList<MenuGroupSpec> MenuGroups { get; } = WindowMenu.BuildGroups();
    public int ActiveMenuIndex => _activeMenu.Value;
    public IReadOnlyList<MenuItemSpec> ActiveMenuItems =>
        _activeMenu.Value >= 0 && _activeMenu.Value < MenuGroups.Count
            ? MenuGroups[_activeMenu.Value].Items
            : [];
    public string MenuButtonClass(int index) =>
        _activeMenu.Value == index ? "titlebar-menu-btn active" : "titlebar-menu-btn";
    public string MenuPopupStyle
    {
        get
        {
            // 图标 20 + 名称(~78) + 间距 + 每个菜单项约 54px
            var left = 128 + Math.Max(0, _activeMenu.Value) * 56;
            return "left: " + left + "px;";
        }
    }
    public bool IsMenuOpen(int index) => _activeMenu.Value == index;
    public void ToggleMenu(int index) => _activeMenu.Value = _activeMenu.Value == index ? -1 : index;
    public void CloseMenu() => _activeMenu.Value = -1;
    public void InvokeMenuItem(MenuItemSpec item)
    {
        CloseMenu();
        item.Click?.Invoke();
    }

    /// <summary>设置导航项图标（统一单色几何符号，对齐 OpenCode desktop 设置页）。</summary>
    public string SettingsTabIcon(string tab) => tab switch
    {
        "preferences" => "◉",
        "appearance" => "◐",
        "permissions" => "▣",
        "notifications" => "◎",
        "shortcuts" => "⊞",
        "providers" => "◈",
        "models" => "✦",
        "extensions" => "▤",
        "projects" => "▦",
        "workspaces" => "◫",
        "servers" => "≡",
        "pairing" => "⇄",
        "browser" => "◍",
        "experiments" => "◇",
        "about" => "ⓘ",
        _ => "•",
    };

    public string PromptPlaceholder => T("placeholder.prompt");
    public string ComposerPlaceholder => T("composer.placeholder");

    // 主对话区 composer（对齐 OpenCode desktop）
    public string ComposerModeLabel => _mode.Value == AgentKind.Plan ? "Plan" : "Build";
    public string ComposerModelCaption =>
        $"{ComposerProviderLabel}  {ProviderCatalog.ModelLabel(_modelNameText.Value)}  {EffortLabel(_effort.Value)}";
    public string ComposerProviderLabel => _providerId.Value == "opencode-free" ? "OpenCode API" : ProviderLabel;
    public bool ShowModelPicker => _showModelPicker.Value;
    public string Effort => _effort.Value;
    public string EffortClass(string level) => _effort.Value == level ? "effort-btn selected" : "effort-btn";

    public void ToggleMode() => SetMode(_mode.Value == AgentKind.Build ? AgentKind.Plan : AgentKind.Build);
    public void ToggleModelPicker() { _showModelPicker.Value = !_showModelPicker.Value; if (_showModelPicker.Value) ApplyTheme(); }
    public void CloseModelPicker() => _showModelPicker.Value = false;
    public void SetEffort(string level) => _effort.Value = level;
    public void SetEffortLow() => _effort.Value = "low";
    public void SetEffortHigh() => _effort.Value = "high";
    public void SetEffortMax() => _effort.Value = "max";
    public IReadOnlyList<string> EffortLevels { get; } = ["low", "high", "max"];
    public string EffortLabel(string level) => level switch
    {
        "low" => T("effort.low"),
        "max" => T("effort.max"),
        _ => T("effort.high"),
    };
    public string ModelPickerItemClass(ModelPickerEntry entry) =>
        _modelNameText.Value == entry.Id && _providerId.Value == entry.ProviderId
            ? "picker-item selected" : "picker-item";
    public void SelectAutoModel() => SelectModelFromPicker("auto");
    public void SelectModelFromPicker(string model)
    {
        if (model == "auto")
        {
            // Auto：回到当前供应商默认模型
            var preset = ProviderCatalog.Get(_providerId.Value);
            _modelNameText.Value = preset.DefaultModel;
        }
        else
        {
            // 从下拉选择免费模型时，同步切到 OpenCode Free 供应商并真正应用配置
            var isFree = _freeModels.Value.Any(m => m.Id == model);
            if (isFree && _providerId.Value != "opencode-free")
            {
                _providerId.Value = "opencode-free";
                _baseUrl.Value = OpenCodeFreeClient.InferenceBaseUrl;
                _apiKeyEnv.Value = "OPENCODE_API_KEY";
            }
            _modelNameText.Value = model;
        }
        _showModelPicker.Value = false;
        SaveAndApplyModelConfig();
    }

    /// <summary>模型选择弹层的收藏项（Auto · 当前已连接供应商）。</summary>
    public string AutoFavoriteLabel => $"Auto · {ProviderLabel}";

    /// <summary>
    /// 模型选择弹层分组：按「已连接的供应商」动态联动，
    /// 每个供应商只显示已启用的模型（OpenCode Free 走 DisabledModels 开关），并支持搜索过滤。
    /// </summary>
    public IReadOnlyList<ModelPickerGroup> ModelPickerGroups
    {
        get
        {
            var q = _modelSearch.Value.Trim();
            var groups = new List<ModelPickerGroup>();
            foreach (var preset in ConnectedProviders)
            {
                if (preset == ProviderCatalog.Custom) continue;
                var entries = new List<ModelPickerEntry>();
                if (preset.Id == "opencode-free")
                {
                    foreach (var m in _freeModels.Value)
                    {
                        if (_disabledModels.Value.Contains(m.Id)) continue;
                        if (!string.IsNullOrEmpty(q) &&
                            !m.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !m.Id.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        entries.Add(new ModelPickerEntry(m.Id, m.Name, preset.Id, "OpenCode API", m.Free));
                    }
                }
                else
                {
                    foreach (var modelId in preset.Models)
                    {
                        if (_disabledModels.Value.Contains(modelId)) continue;
                        var name = ProviderCatalog.ModelLabel(modelId);
                        if (!string.IsNullOrEmpty(q) &&
                            !name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                            !modelId.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                        entries.Add(new ModelPickerEntry(modelId, name, preset.Id, preset.DisplayName, false));
                    }
                }
                if (entries.Count > 0)
                    groups.Add(new ModelPickerGroup(preset.Id, preset.DisplayName, entries));
            }
            // 当前选中的供应商排在最前
            return groups.OrderByDescending(g => g.ProviderId == _providerId.Value).ToList();
        }
    }

    /// <summary>从弹层选择任意供应商的模型：切换供应商、模型并真正应用。</summary>
    public void SelectPickerEntry(ModelPickerEntry entry)
    {
        var preset = ProviderCatalog.Get(entry.ProviderId);
        _providerId.Value = preset.Id;
        _baseUrl.Value = preset.BaseUrl;
        _apiKeyEnv.Value = preset.ApiKeyEnv;
        _modelNameText.Value = entry.Id;
        _showModelPicker.Value = false;
        SaveAndApplyModelConfig();
    }
    public string SenderHint => T("sender.hint");
    public string WelcomePromptsTitle => T("welcome.promptsTitle");
    public IReadOnlyList<string> WelcomePrompts { get; } =
    [
        "读取当前目录结构，说明这个项目的核心模块。",
        "检查 README.md 并总结功能特性。",
        "列出所有测试文件并说明测试覆盖。",
    ];

    public void FillPrompt(string prompt) => _draft.Value = prompt;

    public IReadOnlyList<SavedPermissionRule> PermissionRules => _permissionRules.Value;
    public State<string> PermTool => _permTool;
    public State<string> PermPattern => _permPattern;
    public string PermBehavior => _permBehavior.Value;
    public string PermBehaviorLabel => T("perm.behavior." + _permBehavior.Value);
    public string PermBehaviorLabelFor(PermissionBehavior behavior) => T("perm.behavior." + behavior.ToString().ToLowerInvariant());

    public IReadOnlyList<SlashCommand> SlashSuggestions => SlashCommandCatalog.Filter(_draft.Value);
    public bool ShowSlashSuggestions => _draft.Value.TrimStart().StartsWith('/') && SlashSuggestions.Count > 0;
    public string SlashCommandLabel(SlashCommand command) => T(command.DescriptionKey);
    public string QueuedLabel => Tf("queue.label", _queuedCount.Value);
    public string QueuedHint => _queuedCount.Value > 0 ? QueuedLabel : "";

    public string ModelLabel(string id) => ProviderCatalog.ModelLabel(id);

    public bool IsOpenCodeFree => _providerId.Value == "opencode-free";

    public OpenCodeAccount Account => _account.Value;
    public bool IsAccountConnected => _account.Value.IsConnected;
    public string AccountDisplayName => _account.Value.DisplayName;
    /// <summary>账号头像首字（对齐 Trae 侧边栏底部账号入口）。</summary>
    public string AccountAvatar => string.IsNullOrWhiteSpace(AccountDisplayName)
        ? "O" : AccountDisplayName.Trim()[..1].ToUpperInvariant();
    /// <summary>套餐标签：已登录 OAuth 为 Pro，API Key 为 API，匿名为免费。</summary>
    public string AccountPlanLabel => _account.Value.Kind switch
    {
        "oauth" => "Pro+",
        "key" => "API",
        _ => T("account.free"),
    };
    public readonly State<bool> _showAccountMenu = new(false);
    public bool ShowAccountMenu => _showAccountMenu.Value;
    public void ToggleAccountMenu() { _showAccountMenu.Value = !_showAccountMenu.Value; if (_showAccountMenu.Value) ApplyTheme(); }
    public void CloseAccountMenu() => _showAccountMenu.Value = false;
    /// <summary>从账号菜单打开 OpenCode 账号连接/登录。</summary>
    public void OpenAccountSettings()
    {
        CloseAccountMenu();
        OpenConnectDialog("opencode");
    }
    public void ReportIssue()
    {
        CloseAccountMenu();
        OpenUrl("https://github.com/anomalyco/opencode/issues");
    }
    public string DeviceLoginStatus => _deviceLoginStatus.Value;
    public readonly State<string> _deviceVerifyUrl = new("");
    public readonly State<string> _deviceUserCode = new("");
    public string DeviceVerifyUrl => _deviceVerifyUrl.Value;
    public string DeviceUserCode => _deviceUserCode.Value;
    public bool HasDeviceVerify => !string.IsNullOrEmpty(_deviceVerifyUrl.Value);
    public void OpenDeviceBrowser() => OpenBrowser(_deviceVerifyUrl.Value);
    public void CopyDeviceVerify() => _ = CopyTextToClipboard(_deviceVerifyUrl.Value);
    public State<string> AccountKeyInput => _accountKeyInput;
    public IReadOnlyList<OpenCodeModelInfo> FreeModels => _freeModels.Value;
    public State<string> ModelSearch => _modelSearch;
    public string TitleGenerationModel => _titleGenerationModel.Value;
    public string TitleGenerationLabel => _titleGenerationModel.Value == "auto" ? T("label.auto") : ProviderCatalog.ModelLabel(_titleGenerationModel.Value);
    public bool FreeGroupExpanded => _freeGroupExpanded.Value;
    public bool ConnectionConfigExpanded => _connectionConfigExpanded.Value;

    public IReadOnlyList<OpenCodeModelInfo> FilteredFreeModels
    {
        get
        {
            var q = _modelSearch.Value.Trim();
            if (string.IsNullOrEmpty(q)) return _freeModels.Value;
            return _freeModels.Value
                .Where(m => m.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public bool IsModelEnabled(string id) => !_disabledModels.Value.Contains(id);
    public string ModelToggleClass(string id) => IsModelEnabled(id) ? "model-toggle on" : "model-toggle off";

    public void ToggleModelEnabled(string id)
    {
        // 必须替换 State 值（而非原地修改集合），才能触发 AwAUI 重渲染
        var next = new HashSet<string>(_disabledModels.Value);
        if (!next.Add(id)) next.Remove(id);
        _disabledModels.Value = next;
        _settings.DisabledModels = next.ToList();
        SaveSettings();
    }

    public void ToggleFreeGroup() => _freeGroupExpanded.Value = !_freeGroupExpanded.Value;
    public void ToggleConnectionConfig() => _connectionConfigExpanded.Value = !_connectionConfigExpanded.Value;
    public void CycleTitleGenerationModel() => _ = CycleTitleGenerationModelAsync();

    private async Task CycleTitleGenerationModelAsync()
    {
        var options = new List<string> { "auto" };
        options.AddRange(_freeModels.Value.Take(8).Select(m => m.Id));
        var idx = options.IndexOf(_titleGenerationModel.Value);
        _titleGenerationModel.Value = options[(idx + 1) % options.Count];
        _settings.TitleGenerationModel = _titleGenerationModel.Value;
        SaveSettings();
        await Task.CompletedTask;
    }

    /// <summary>已连接供应商：无需密钥、OpenCode Free、环境变量已配置或本地已保存凭据的供应商。</summary>
    public IReadOnlyList<ProviderPreset> ConnectedProviders
    {
        get
        {
            var creds = _credentialStore?.Load() ?? new Dictionary<string, string>();
            return ProviderCatalog.All.Where(p =>
                p == ProviderCatalog.Custom ||
                !p.RequiresApiKey ||
                p.Id == "opencode-free" ||
                creds.ContainsKey(p.Id) ||
                (!string.IsNullOrWhiteSpace(p.ApiKeyEnv) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(p.ApiKeyEnv)))
            ).ToList();
        }
    }

    /// <summary>热门供应商中尚未连接的部分（对齐 OpenCode 已连接/待连接分区）。</summary>
    public IReadOnlyList<HotProvider> UnconnectedPopularProviders
    {
        get
        {
            var connected = ConnectedProviders.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return ProviderCatalog.Popular.Where(p =>
                p.PresetId is null || !connected.Contains(p.PresetId)).ToList();
        }
    }

    public string ProviderLabel => ProviderCatalog.Get(_providerId.Value).DisplayName;

    public string ApiKeyStatus
    {
        get
        {
            var env = _apiKeyEnv.Value.Trim();
            var hasEnv = !string.IsNullOrEmpty(env) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(env));
            if (hasEnv) return T("apiKey.configured");
            var stored = _credentialStore?.Get(ProviderCatalog.Detect(_baseUrl.Value).Id);
            if (!string.IsNullOrEmpty(stored)) return T("apiKey.configured");
            return env.Length == 0 ? T("apiKey.local") : T("apiKey.missing");
        }
    }

    public string ProviderClass(string id) =>
        _providerId.Value == id ? "provider-card selected" : "provider-card";

    public string ProviderRowClass(string id) =>
        _providerId.Value == id ? "provider-row connected selected" : "provider-row connected";

    public string ModelClass(string model) =>
        _modelNameText.Value == model ? "model-chip selected" : "model-chip";

    public void Initialize()
    {
        var workspace = ResolveWorkspace();
        _workspace.Value = workspace;
        _store = new SessionStore(workspace);
        _permissionRuleStore = new PermissionRuleStore(workspace);
        _accountStore = new OpenCodeAccountStore(workspace);
        _credentialStore = new ProviderCredentialStore(workspace);
        _openCodeClient = new OpenCodeFreeClient(
            cachePath: Path.Combine(workspace, ".opencode-net", "opencode-models.json"));
        _account.Value = _accountStore.Load();
        _freeModels.Value = ProviderCatalog.FreeModels().ToList();
        if (_account.Value.IsConnected)
        {
            if (_account.Value.NeedsRefresh) _ = RefreshAccountTokenAsync();
            _ = RefreshFreeModelsAsync();
        }
        RefreshPermissionRules();
        LoadSettings();
        _ = InitializeRunStoreAsync(workspace);

        if (_serverMode.Value)
        {
            _client = new OpenCodeClient(_serverUrl.Value);
            _ = InitializeRemoteAsync();
            return;
        }

        try
        {
            var config = ConfigLoader.Load(workspace);
            LoadConfigIntoUi(config);
            InitializeAgent(config, createNewSession: true);
        }
        catch (Exception ex)
        {
            _status.Value = Tf("status.initFailed", ex.Message);
        }
    }

    private async Task InitializeRunStoreAsync(string workspace)
    {
        try
        {
            var store = new SqliteRunEventStore(Path.Combine(workspace, ".opencode-net", "runs.db"));
            await store.InitializeAsync("desktop");
            var pending = await store.RecoverAsync("desktop");
            _coordinator = new SessionRunCoordinator(HandleRunRequestAsync, store);
            await _coordinator.RestoreAsync(pending);
            if (pending.Count > 0)
                _status.Value = Tf("status.recoveredRuns", pending.Count);
        }
        catch (Exception)
        {
            // 持久化失败时退回内存协调器，不影响 Desktop 基本可用。
            _coordinator = new SessionRunCoordinator(HandleRunRequestAsync);
        }
    }

    public async Task InitializeRemoteAsync()
    {
        try
        {
            var config = ConfigLoader.Load(_workspace.Value);
            LoadConfigIntoUi(config);
            var info = await _client!.Server.GetInfoAsync();
            _status.Value = Tf("status.serverConnected", info.Version);
            await RefreshSessionsRemoteAsync();
        }
        catch (Exception ex)
        {
            _status.Value = Tf("status.serverFailed", ex.Message);
        }
    }

    public void ToggleServerMode()
    {
        _serverMode.Value = !_serverMode.Value;
        if (_serverMode.Value) _client = new OpenCodeClient(_serverUrl.Value);
        SaveSettings();
        _ = _serverMode.Value ? InitializeRemoteAsync() : Task.CompletedTask;
        _status.Value = Tf("status.serverMode", _serverMode.Value ? T("label.on") : T("label.off"));
    }

    public void ApplyServerUrl()
    {
        _client = new OpenCodeClient(_serverUrl.Value);
        SaveSettings();
        _ = InitializeRemoteAsync();
    }

    public void InitializeAgent(OpenCodeNetConfig config, bool createNewSession)
    {
        var baseUrl = ResolveWithEnv("OPENAI_BASE_URL", config.BaseUrl, "https://api.openai.com/v1");
        var modelName = ResolveWithEnv("OPENCODE_MODEL", config.Model, "");

        if (string.IsNullOrWhiteSpace(modelName))
        {
            _status.Value = T("status.notConfigured");
            RefreshSessions();
            return;
        }

        var apiKeyEnv = string.IsNullOrWhiteSpace(config.ApiKeyEnv) ? "OPENAI_API_KEY" : config.ApiKeyEnv;
        var provider = ProviderCatalog.Detect(baseUrl);
        var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        if (string.IsNullOrEmpty(apiKey))
            apiKey = _credentialStore?.Get(provider.Id);
        if (provider.Id == "opencode-free")
        {
            // OpenCode Free：已登录用账号 token，未登录用匿名 "public"（对齐 OpenCode 免费模式）
            var account = _accountStore?.Load() ?? new OpenCodeAccount();
            apiKey = string.IsNullOrEmpty(apiKey) ? account.EffectiveToken : apiKey;
        }
        else if (provider.Id == "codebuddy" && string.IsNullOrEmpty(apiKey))
        {
            apiKey = "codebuddy"; // 对齐 opencode-codebuddy-oauth 的占位 apiKey，实际鉴权走 Bearer token
        }
        if (string.IsNullOrEmpty(apiKey) && !IsLocalEndpoint(baseUrl))
        {
            _status.Value = Tf("status.missingApiKey", apiKeyEnv);
            RefreshSessions();
            return;
        }

        _http?.Dispose();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };

        double? temperature = config.Temperature;
        if (temperature is null && double.TryParse(_temperature.Value, out var parsed))
            temperature = parsed;

        IChatModel chatModel = new OpenAiCompatibleModel(_http, new OpenAiModelOptions
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Model = modelName,
            Temperature = temperature,
        });

        var tools = new ToolRegistry(BuiltInTools.CreateAll());
        _tools = tools;
        var permissions = PermissionService.FromConfig(
            config.Permission,
            new PermissionRuleStore(_workspace.Value).List());
        var loopOptions = new AgentLoopOptions { MaxSteps = config.MaxSteps ?? 30 };
        _loop = new AgentLoop(chatModel, tools, permissions, _workspace.Value, loopOptions);

        _agentsMd = ConfigLoader.LoadAgentsMd(_workspace.Value);
        _modelName = modelName;

        if (createNewSession || _session is null)
        {
            _mode.Value = AgentKind.Build;
            _session = Session.New(_mode.Value, _modelName);
        }
        else
        {
            _session.Model = _modelName;
            _session.AgentKind = _mode.Value;
        }

        UpdatePrompt();
        _model.Value = _modelName;
        _sessionId.Value = _session.Id;
        RefreshSessions();
        _status.Value = T("status.ready");
    }

    public static string ResolveWithEnv(string envName, string? configured, string fallback)
    {
        var env = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured;
    }

    public static string ResolveWorkspace()
    {
        var explicitPath = Environment.GetEnvironmentVariable("OPENCODE_NET_WORKSPACE");
        return string.IsNullOrWhiteSpace(explicitPath)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(explicitPath);
    }

    public void LoadSettings()
    {
        _settings = DesktopSettingsStore.Load(_workspace.Value);
        _settings.DisabledModels ??= [];
        _theme.Value = _settings.Theme;
        _colorScheme.Value = string.IsNullOrEmpty(_settings.ColorScheme) ? _settings.Theme : _settings.ColorScheme;
        _themePalette.Value = string.IsNullOrEmpty(_settings.ThemePalette) ? "vscode" : _settings.ThemePalette;
        _screenReader.Value = string.IsNullOrEmpty(_settings.ScreenReader) ? "auto" : _settings.ScreenReader;
        _layout.Value = _settings.Layout;
        _language.Value = _settings.Language;
        _newSessionLocation.Value = _settings.NewSessionLocation;
        _worktree.Value = _settings.Worktree;
        _autoAcceptPermissions.Value = _settings.AutoAcceptPermissions;
        _followUp.Value = _settings.FollowUpBehavior;
        _serverMode.Value = _settings.ServerMode;
        _serverUrl.Value = _settings.ServerUrl;
        _fontSize.Value = _settings.FontSize;
        _sidebarSort.Value = _settings.SidebarSort;
        _reduceMotion.Value = _settings.ReduceMotion;
        _smoothTimeline.Value = _settings.SmoothTimeline;
        _scrollToBottomOnSubmit.Value = _settings.ScrollToBottomOnSubmit;
        _wrapCodeBlocks.Value = _settings.WrapCodeBlocks;
        _fileLinks.Value = _settings.FileLinks;
        _showTimestamps.Value = _settings.ShowTimestamps;
        _sounds.Value = _settings.Sounds;
        _keepBackgroundService.Value = _settings.KeepBackgroundService;
        _closeToTray.Value = _settings.CloseToTray;
        _autoCheckUpdates.Value = _settings.AutoCheckUpdates;
        _spellCheck.Value = _settings.SpellCheck;
        _terminalOptionAsMeta.Value = _settings.TerminalOptionAsMeta;
        _pinchZoom.Value = _settings.PinchZoom;
        _titleGenerationModel.Value = _settings.TitleGenerationModel;
        _disabledModels.Value = new HashSet<string>(_settings.DisabledModels);
        ApplyFontSize();
    }

    public void SaveSettings()
    {
        _settings.Theme = _theme.Value;
        _settings.ColorScheme = _colorScheme.Value;
        _settings.ThemePalette = _themePalette.Value;
        _settings.ScreenReader = _screenReader.Value;
        _settings.Layout = _layout.Value;
        _settings.Language = _language.Value;
        _settings.NewSessionLocation = _newSessionLocation.Value;
        _settings.Worktree = _worktree.Value;
        _settings.AutoAcceptPermissions = _autoAcceptPermissions.Value;
        _settings.FollowUpBehavior = _followUp.Value;
        _settings.ServerMode = _serverMode.Value;
        _settings.ServerUrl = _serverUrl.Value;
        _settings.FontSize = _fontSize.Value;
        _settings.SidebarSort = _sidebarSort.Value;
        _settings.ReduceMotion = _reduceMotion.Value;
        _settings.SmoothTimeline = _smoothTimeline.Value;
        _settings.ScrollToBottomOnSubmit = _scrollToBottomOnSubmit.Value;
        _settings.WrapCodeBlocks = _wrapCodeBlocks.Value;
        _settings.FileLinks = _settings.FileLinks;
        _settings.ShowTimestamps = _showTimestamps.Value;
        _settings.Sounds = _settings.Sounds;
        _settings.KeepBackgroundService = _keepBackgroundService.Value;
        _settings.CloseToTray = _closeToTray.Value;
        _settings.AutoCheckUpdates = _autoCheckUpdates.Value;
        _settings.SpellCheck = _spellCheck.Value;
        _settings.TerminalOptionAsMeta = _terminalOptionAsMeta.Value;
        _settings.PinchZoom = _pinchZoom.Value;
        _settings.TitleGenerationModel = _titleGenerationModel.Value;
        _settings.DisabledModels = _disabledModels.Value.ToList();
        DesktopSettingsStore.Save(_workspace.Value, _settings);
    }

    public void LoadConfigIntoUi(OpenCodeNetConfig config)
    {
        var baseUrl = ResolveWithEnv("OPENAI_BASE_URL", config.BaseUrl, "https://api.openai.com/v1");
        var model = ResolveWithEnv("OPENCODE_MODEL", config.Model, "");
        var provider = ProviderCatalog.Detect(baseUrl);

        _providerId.Value = provider.Id;
        _baseUrl.Value = baseUrl;
        _modelNameText.Value = model;
        _apiKeyEnv.Value = string.IsNullOrWhiteSpace(config.ApiKeyEnv) ? provider.ApiKeyEnv : config.ApiKeyEnv;
        _temperature.Value = config.Temperature?.ToString() ?? "0.2";
        _maxSteps.Value = config.MaxSteps ?? 30;
        _modelStatus.Value = string.IsNullOrWhiteSpace(model)
            ? T("status.noModel")
            : Tf("status.modelCurrent", provider.DisplayName, model);
    }

    public OpenCodeNetConfig BuildConfigFromUi()
    {
        var config = ConfigLoader.Load(_workspace.Value);
        config.Model = _modelNameText.Value.Trim();
        config.BaseUrl = _baseUrl.Value.Trim();
        config.ApiKeyEnv = string.IsNullOrWhiteSpace(_apiKeyEnv.Value) ? null : _apiKeyEnv.Value.Trim();
        config.Temperature = double.TryParse(_temperature.Value, out var temperature) ? temperature : null;
        config.MaxSteps = _maxSteps.Value;
        return config;
    }

    public void SelectProvider(string id)
    {
        var provider = ProviderCatalog.Get(id);
        _providerId.Value = provider.Id;
        _baseUrl.Value = provider.BaseUrl;
        _apiKeyEnv.Value = provider.ApiKeyEnv;
        _modelNameText.Value = provider.DefaultModel;
        _modelStatus.Value = Tf("status.modelSelected", provider.DisplayName);
    }

    public void SelectModel(string model) => _modelNameText.Value = model;

    /// <summary>发起设备码 OAuth 登录（OpenCode Console 账号）。</summary>
    public void StartDeviceLogin() => _ = StartDeviceLoginAsync();

    public async Task StartDeviceLoginAsync()
    {
        if (_openCodeClient is null || _accountStore is null) return;
        try
        {
            OpenCodeCallbackSink.Clear();
            _deviceLoginStatus.Value = T("account.deviceStarting");
            _deviceVerifyUrl.Value = "";
            _deviceUserCode.Value = "";
            var device = await _openCodeClient.StartDeviceLoginAsync();
            _deviceLogin = device;
            // 改写为 opencode-desktop 客户端并携带 return_window，使 Console 批准后回调本应用
            var windowId = _workspace.Value.GetHashCode().ToString("X8");
            var verificationUrl = OpenCodeFreeClient.BuildDesktopVerificationUrl(device.VerificationUri, windowId);
            _deviceVerifyUrl.Value = verificationUrl;
            _deviceUserCode.Value = device.UserCode;
            _deviceLoginStatus.Value = Tf("account.deviceHint", device.UserCode, verificationUrl);
            OpenBrowser(verificationUrl);
            await PollDeviceLoginAsync(device);
        }
        catch (Exception ex)
        {
            _deviceLoginStatus.Value = Tf("account.deviceFailed", ex.Message);
        }
    }

    private async Task PollDeviceLoginAsync(DeviceCodeResult device)
    {
        if (_openCodeClient is null || _accountStore is null) return;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, device.ExpiresIn));
        var interval = Math.Max(2, device.Interval);
        while (DateTimeOffset.UtcNow < deadline)
        {
            // 收到 Console 回调（opencodenet://console/authorized）时立即轮询一次，无需等待下个间隔
            var callbackReceived = false;
            while (OpenCodeCallbackSink.TryTake(out var url))
            {
                if (OpenCodeFreeClient.ParseConsoleReturn(url) is not null)
                    callbackReceived = true;
            }
            if (!callbackReceived)
                await Task.Delay(Math.Min(interval, 2) * 1000);
            else
                _deviceLoginStatus.Value = T("account.callbackReceived");

            try
            {
                var account = await _openCodeClient.PollDeviceTokenAsync(device);
                if (account is null)
                {
                    _deviceLoginStatus.Value = T("account.deviceWaiting");
                    continue;
                }
                _accountStore.Save(account);
                _account.Value = account;
                _deviceLogin = null;
                _deviceVerifyUrl.Value = "";
                _deviceUserCode.Value = "";
                _deviceLoginStatus.Value = Tf("account.connected", account.DisplayName);
                _showConnectDialog.Value = false;
                ApplyOpenCodeAccount();
                return;
            }
            catch (Exception ex)
            {
                _deviceLoginStatus.Value = Tf("account.deviceFailed", ex.Message);
                return;
            }
        }
        _deviceLoginStatus.Value = T("account.deviceExpired");
    }

    /// <summary>用 API Key 连接 OpenCode 账号。</summary>
    public void ConnectWithApiKey() => _ = ConnectWithApiKeyAsync();

    public async Task ConnectWithApiKeyAsync()
    {
        var key = _providerKeyInput.Value.Trim();
        if (key.Length == 0 || _openCodeClient is null || _accountStore is null)
        {
            _deviceLoginStatus.Value = T("account.keyRequired");
            return;
        }
        try
        {
            var account = await _openCodeClient.ConnectWithKeyAsync(key);
            _accountStore.Save(account);
            _account.Value = account;
            _providerKeyInput.Value = "";
            _showConnectDialog.Value = false;
            _deviceLoginStatus.Value = Tf("account.connected", account.DisplayName);
            ApplyOpenCodeAccount();
        }
        catch (Exception ex)
        {
            _deviceLoginStatus.Value = Tf("account.deviceFailed", ex.Message);
        }
    }

    public async Task DisconnectAccountAsync()
    {
        if (_accountStore is null || _openCodeClient is null) return;
        await _openCodeClient.RevokeAsync(_account.Value);
        _accountStore.Clear();
        _account.Value = new OpenCodeAccount();
        _deviceLoginStatus.Value = T("account.disconnected");
        ApplyOpenCodeAccount();
    }

    public void DisconnectAccount() { CloseAccountMenu(); _ = DisconnectAccountAsync(); }

    /// <summary>刷新 OpenCode Free 公开模型目录。</summary>
    public void RefreshFreeModels() => _ = RefreshFreeModelsAsync();

    public async Task RefreshFreeModelsAsync()
    {
        if (_openCodeClient is null) return;
        _deviceLoginStatus.Value = T("account.loadingModels");
        var models = await _openCodeClient.FetchModelsAsync();
        _freeModels.Value = models.ToList();
        _deviceLoginStatus.Value = Tf("account.modelsLoaded", models.Count);
    }

    /// <summary>自动刷新过期的 OAuth 令牌并持久化（对齐 origin/dev oauth 续期）。</summary>
    public async Task RefreshAccountTokenAsync()
    {
        if (_openCodeClient is null || _accountStore is null || !_account.Value.NeedsRefresh) return;
        var refreshed = await _openCodeClient.RefreshTokenAsync(_account.Value);
        if (refreshed is not null)
        {
            _accountStore.Save(refreshed);
            _account.Value = refreshed;
        }
        else
        {
            _status.Value = T("account.refreshFailed");
        }
    }

    private void ApplyOpenCodeAccount()
    {
        if (_providerId.Value != "opencode-free") return;
        SelectProvider("opencode-free");
        if (_session is not null || !_busy.Value)
            SaveAndApplyModelConfig();
    }

    /// <summary>打开系统默认浏览器（多级回退，规避 UseShellExecute 在部分环境静默失败）。</summary>
    private void OpenBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        // 1) cmd /c start：最可靠，走系统 URL 关联
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c start \"\" \"{url.Replace("\"", "")}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is not null) return;
        }
        catch (Exception) { }
        // 2) 显式常见浏览器路径
        foreach (var browser in new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        })
        {
            if (!File.Exists(browser)) continue;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = browser, Arguments = url, UseShellExecute = true });
                return;
            }
            catch (Exception) { }
        }
        // 3) 直接 ShellExecute
        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
        catch (Exception) { }
    }

    public void DecreaseMaxSteps() => _maxSteps.Value = Math.Max(1, _maxSteps.Value - 1);

    public void IncreaseMaxSteps() => _maxSteps.Value = Math.Min(200, _maxSteps.Value + 1);

    public void SaveAndApplyModelConfig() => _ = SaveAndApplyModelConfigAsync();

    public async Task SaveAndApplyModelConfigAsync()
    {
        if (_busy.Value)
        {
            _modelStatus.Value = T("status.cannotSwitch");
            return;
        }

        try
        {
            var config = BuildConfigFromUi();
            ConfigLoader.Save(_workspace.Value, config);
            InitializeAgent(config, createNewSession: false);
            _modelStatus.Value = Tf("status.savedApplied", ProviderLabel, _modelNameText.Value);
        }
        catch (Exception ex)
        {
            _modelStatus.Value = Tf("status.saveFailed", ex.Message);
        }
    }

    public void TestConnection() => _ = TestConnectionAsync();

    public async Task TestConnectionAsync()
    {
        _testResult.Value = T("status.testing");
        try
        {
            if (_serverMode.Value)
            {
                var client = new OpenCodeClient(_serverUrl.Value);
                var info = await client.Server.GetInfoAsync();
                _testResult.Value = Tf("status.testSuccess", $"OpenCodeNet.Server {info.Version}");
                return;
            }

            var config = BuildConfigFromUi();
            if (string.IsNullOrWhiteSpace(config.Model))
            {
                _testResult.Value = T("status.testModelEmpty");
                return;
            }

            var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "https://api.openai.com/v1" : config.BaseUrl!;
            var apiKeyEnv = config.ApiKeyEnv;
            var apiKey = string.IsNullOrWhiteSpace(apiKeyEnv) ? null : Environment.GetEnvironmentVariable(apiKeyEnv);
            var provider = ProviderCatalog.Detect(baseUrl);
            if (string.IsNullOrEmpty(apiKey))
                apiKey = _credentialStore?.Get(provider.Id);
            if (provider.Id == "opencode-free")
                apiKey = string.IsNullOrEmpty(apiKey) ? (_accountStore?.Load().EffectiveToken ?? "public") : apiKey;
            if (!IsLocalEndpoint(baseUrl) && string.IsNullOrEmpty(apiKey))
            {
                _testResult.Value = Tf("status.testMissingKey", apiKeyEnv ?? "OPENAI_API_KEY");
                return;
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            IChatModel model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
            {
                BaseUrl = baseUrl,
                ApiKey = apiKey,
                Model = config.Model!,
                Temperature = config.Temperature,
            });

            var turn = await model.CompleteAsync([ChatMessage.User("请只回复 OK")], []);
            _testResult.Value = string.IsNullOrWhiteSpace(turn.Text)
                ? T("status.testEmpty")
                : Tf("status.testSuccess", Truncate(turn.Text.ReplaceLineEndings(" "), 120));
        }
        catch (Exception ex)
        {
            _testResult.Value = ex switch
            {
                ModelHttpException { ErrorCode: "FreeUsageLimitError" } => T("status.opencodeFreeLimit"),
                ModelHttpException { StatusCode: 403 } => T("status.opencode403"),
                _ => Tf("status.testFailed", ex.Message),
            };
        }
    }

    public void ApplyTheme() => _applyTheme(_theme.Value);

    public void OpenSettings()
    {
        CloseAccountMenu();
        _showSettings.Value = true;
        ApplyTheme();
    }

    public void CloseSettings()
    {
        SaveSettings();
        _showSettings.Value = false;
        _status.Value = T("status.settingsSaved");
    }

    public void SelectSettingsTab(string tab) => _settingsTab.Value = tab;

    public void OpenSwitcher()
    {
        _switcherQuery.Value = "";
        _switcherTab.Value = "all";
        _showSwitcher.Value = true;
        ApplyTheme();
    }

    public void CloseSwitcher() => _showSwitcher.Value = false;
    public void Noop() { }

    public void SelectSwitcherTab(string tab) => _switcherTab.Value = tab;

    public string SwitcherTabClass(string tab) =>
        _switcherTab.Value == tab ? "switcher-tab selected" : "switcher-tab";

    public void ExecuteSwitcherCommand(string id)
    {
        CloseSwitcher();
        switch (id)
        {
            case "new-session": NewSession(); break;
            case "toggle-mode": SetMode(_mode.Value == AgentKind.Build ? AgentKind.Plan : AgentKind.Build); break;
            case "toggle-terminal": ToggleTerminal(); break;
            case "open-settings": OpenSettings(); break;
            case "open-permissions": OpenSettings(); SelectSettingsTab("permissions"); break;
            case "export-session": ExecuteSlashCommand("/export"); break;
            case "clear-timeline": ExecuteSlashCommand("/clear"); break;
            case "toggle-theme": CycleTheme(); break;
            case "toggle-auto-accept": ToggleAutoAccept(); break;
            case "refresh-sessions": RefreshSessions(); break;
            case "stop-run": CancelRun(); break;
            case "ant-design-gallery": OpenAntDesignGallery(); break;
        }
    }

    public void OpenSwitcherSession(string id)
    {
        CloseSwitcher();
        ResumeSession(id);
    }

    public void OpenSwitcherSetting(string tab)
    {
        CloseSwitcher();
        OpenSettings();
        SelectSettingsTab(tab);
    }

    public void CycleTheme()
    {
        _theme.Value = _theme.Value == "dark" ? "light" : "dark";
        _colorScheme.Value = _theme.Value;
        ApplyTheme();
        SaveSettings();
    }

    /// <summary>设置配色方案（跟随系统 / 浅色 / 深色），并同步生效到整个窗体。</summary>
    public void SetColorScheme(string scheme)
    {
        _colorScheme.Value = scheme;
        _theme.Value = scheme == "system"
            ? (Environment.OSVersion.Platform == PlatformID.Win32NT ? "dark" : "dark")
            : scheme;
        ApplyTheme();
        SaveSettings();
    }
    public void SetColorSchemeSystem() => SetColorScheme("system");
    public void SetColorSchemeLight() => SetColorScheme("light");
    public void SetColorSchemeDark() => SetColorScheme("dark");

    public void OpenThemePicker() { _themeSearch.Value = ""; _showThemePicker.Value = true; ApplyTheme(); }
    public void CloseThemePicker() => _showThemePicker.Value = false;
    public void SelectThemePalette(string id)
    {
        _themePalette.Value = id;
        _showThemePicker.Value = false;
        ApplyTheme();
        SaveSettings();
    }
    public void ToggleThemePickerVariant()
    {
        _theme.Value = _theme.Value == "dark" ? "light" : "dark";
        _colorScheme.Value = _theme.Value;
        ApplyTheme();
        SaveSettings();
    }
    public string ThemePickerVariantLabel => _theme.Value == "dark" ? T("appearance.dark") : T("appearance.light");

    /// <summary>屏幕阅读器模式：auto / on / off（对齐 OpenCode 外观页）。</summary>
    public readonly State<string> _screenReader = new("auto");
    public string ScreenReaderLabel => _screenReader.Value switch
    {
        "on" => T("appearance.on"),
        "off" => T("appearance.off"),
        _ => T("appearance.auto"),
    };
    public void CycleScreenReader()
    {
        _screenReader.Value = _screenReader.Value switch
        {
            "auto" => "on",
            "on" => "off",
            _ => "auto",
        };
        SaveSettings();
    }

    public void CycleLayout()
    {
        _layout.Value = _layout.Value == "sidebar" ? "tabs" : "sidebar";
        SaveSettings();
    }

    public void CycleLanguage()
    {
        var index = UiText.SupportedLanguages.ToList().IndexOf(_language.Value);
        _language.Value = UiText.SupportedLanguages[(index + 1) % UiText.SupportedLanguages.Count];
        var cultureName = _language.Value switch
        {
            "en" => "en-US",
            _ => "zh-CN",
        };
        CultureInfo.DefaultThreadCurrentCulture = new CultureInfo(cultureName);
        CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo(cultureName);
        SaveSettings();
        _status.Value = T("status.settingsSaved");
    }

    public void CycleNewSessionLocation()
    {
        _newSessionLocation.Value = _newSessionLocation.Value == "current-project" ? "workspace-root" : "current-project";
        SaveSettings();
    }

    public void CycleWorktree()
    {
        _worktree.Value = _worktree.Value == "default" ? "new-branch" : "default";
        SaveSettings();
    }

    public void CycleFontSize()
    {
        // 参考 OpenCode Appearance：字号 10–24，默认 14
        _fontSize.Value = _fontSize.Value >= 24 ? 10 : _fontSize.Value + 2;
        ApplyFontSize();
        SaveSettings();
    }

    public void ApplyFontSize() => _applyTheme(_theme.Value);

    // 窗体菜单动作（对齐 OpenCode / VS Code 桌面端 文件/编辑/查看/帮助）
    public void ZoomIn()
    {
        _fontSize.Value = Math.Min(24, _fontSize.Value + 2);
        ApplyFontSize();
        SaveSettings();
    }

    public void ZoomOut()
    {
        _fontSize.Value = Math.Max(10, _fontSize.Value - 2);
        ApplyFontSize();
        SaveSettings();
    }

    public void ZoomReset()
    {
        _fontSize.Value = 14;
        ApplyFontSize();
        SaveSettings();
    }

    public void ToggleFullscreen(AwAUI.UI.Window? window)
    {
        if (window is null) return;
        window.WindowState = window.WindowState == AwAUI.Platform.WindowState.FullScreen
            ? AwAUI.Platform.WindowState.Normal
            : AwAUI.Platform.WindowState.FullScreen;
    }

    public void EditUndo()
    {
        var text = _draft.Value;
        if (text.Length > 0) _draft.Value = text[..^1];
    }

    public void EditRedo() => _status.Value = T("status.noRedo");

    public void EditCut() => _ = CopyDraftToClipboard(clear: true);
    public void EditCopy() => _ = CopyDraftToClipboard(clear: false);
    public void EditPaste() => _ = PasteFromClipboard();

    private async Task CopyDraftToClipboard(bool clear)
    {
        var text = _draft.Value;
        if (string.IsNullOrEmpty(text)) return;
        var clip = _clipboardProvider();
        if (clip is null || !clip.IsSupported) return;
        await clip.SetTextAsync(text);
        if (clear) _draft.Value = "";
    }

    private async Task PasteFromClipboard()
    {
        var clip = _clipboardProvider();
        if (clip is null || !clip.IsSupported) return;
        var text = await clip.GetTextAsync();
        if (!string.IsNullOrEmpty(text)) _draft.Value += text;
    }

    public void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception) { }
    }

    public void OpenLogFolder()
    {
        try
        {
            var dir = Path.Combine(_workspace.Value, ".opencode-net");
            Directory.CreateDirectory(dir);
            OpenUrl(dir);
        }
        catch (Exception ex)
        {
            _status.Value = Tf("status.settingsFailed", ex.Message);
        }
    }

    public void CheckForUpdates() =>
        _status.Value = T("status.upToDate");

    public void CycleSidebarSort()
    {
        _sidebarSort.Value = _sidebarSort.Value == "recent" ? "manual" : "recent";
        RefreshSessions();
        SaveSettings();
    }

    public void ToggleReduceMotion() { _reduceMotion.Value = !_reduceMotion.Value; ApplyFontSize(); SaveSettings(); }
    public void ToggleSmoothTimeline() { _smoothTimeline.Value = !_smoothTimeline.Value; SaveSettings(); }
    public void ToggleScrollToBottomOnSubmit() { _scrollToBottomOnSubmit.Value = !_scrollToBottomOnSubmit.Value; SaveSettings(); }
    public void ToggleWrapCodeBlocks() { _wrapCodeBlocks.Value = !_wrapCodeBlocks.Value; SaveSettings(); }
    public void ToggleFileLinks() { _fileLinks.Value = !_fileLinks.Value; SaveSettings(); }
    public void ToggleShowTimestamps() { _showTimestamps.Value = !_showTimestamps.Value; SaveSettings(); }
    public void ToggleSounds() { _sounds.Value = !_sounds.Value; SaveSettings(); }
    public void ToggleKeepBackgroundService() { _keepBackgroundService.Value = !_keepBackgroundService.Value; SaveSettings(); }
    public void ToggleCloseToTray() { _closeToTray.Value = !_closeToTray.Value; SaveSettings(); }
    public void ToggleAutoCheckUpdates() { _autoCheckUpdates.Value = !_autoCheckUpdates.Value; SaveSettings(); }
    public void ToggleSpellCheck() { _spellCheck.Value = !_spellCheck.Value; SaveSettings(); }
    public void ToggleTerminalOptionAsMeta() { _terminalOptionAsMeta.Value = !_terminalOptionAsMeta.Value; SaveSettings(); }
    public void TogglePinchZoom() { _pinchZoom.Value = !_pinchZoom.Value; SaveSettings(); }

    public void ToggleAutoAccept()
    {
        _autoAcceptPermissions.Value = !_autoAcceptPermissions.Value;
        SaveSettings();
    }

    public void CycleFollowUp()
    {
        _followUp.Value = _followUp.Value == "steer" ? "queue" : "steer";
        SaveSettings();
    }

    public void UpdatePrompt()
    {
        if (_session is not null)
            _systemPrompt = PromptBuilder.Build(_mode.Value, _workspace.Value, _agentsMd,
                _tools is not null ? OpenCodeNet.Core.Codemode.CodeModeToolBridge.RenderInstructions(_tools, _workspace.Value, _mode.Value.ToString().ToLowerInvariant(), _session.Id) : null);
    }

    public void SetMode(AgentKind kind)
    {
        if (_busy.Value) return;
        _mode.Value = kind;
        if (_session is not null)
            _session.AgentKind = kind;
        UpdatePrompt();
        AppendLine("system", kind == AgentKind.Plan ? T("status.modePlan") : T("status.modeBuild"));
        _status.Value = T("status.modeSwitched");
    }

    public void NewSession()
    {
        if (_busy.Value) return;
        if (_serverMode.Value)
        {
            _ = NewRemoteSessionAsync();
            return;
        }
        if (_store is not null && _session is not null && _session.Messages.Count > 0)
            _ = _store.SaveAsync(_session);

        _session = Session.New(_mode.Value, _modelName);
        _sessionId.Value = _session.Id;
        _lines.Value = [];
        _streamingLineId = null;
        UpdatePrompt();
        RefreshSessions();
        _status.Value = T("status.newSession");
    }

    private async Task NewRemoteSessionAsync()
    {
        if (_client is null) return;
        try
        {
            var created = await _client.Session.CreateAsync(ModeShort(_mode.Value), _modelNameText.Value);
            _session = created;
            _sessionId.Value = created.Id;
            _lines.Value = [];
            _streamingLineId = null;
            await RefreshSessionsRemoteAsync();
            _status.Value = T("status.newSession");
        }
        catch (Exception ex)
        {
            _status.Value = Tf("status.serverFailed", ex.Message);
        }
    }

    public void RefreshSessions()
    {
        if (_serverMode.Value)
        {
            _ = RefreshSessionsRemoteAsync();
            return;
        }
        if (_store is null) return;
        var list = _store.List()
            .Where(s => !_settings.ArchivedSessions.Contains(s.Id))
            .ToList();
        if (_sidebarSort.Value == "manual")
            list = list.OrderBy(s => s.UpdatedAt).ToList();
        // 置顶会话优先，其余按当前排序
        list = list.OrderByDescending(s => _settings.PinnedSessions.Contains(s.Id))
            .ThenBy(s => list.IndexOf(s)).ToList();
        _sessions.Value = list.Take(20).ToList();
    }

    public async Task RefreshSessionsRemoteAsync()
    {
        if (_client is null) return;
        _sessions.Value = (await _client.Session.ListAsync(20)).ToList();
    }

    public void ToggleTerminal() => _showTerminal.Value = !_showTerminal.Value;

    public void ClearTerminal() => _terminalLines.Value = [];

    public void CancelTerminalCommand() => _terminalCts?.Cancel();

    public void RunTerminalCommand() => _ = RunTerminalCommandAsync();

    public async Task RunTerminalCommandAsync()
    {
        if (_terminalRunning.Value) return;
        var command = _terminalCommand.Value.Trim();
        if (command.Length == 0) return;

        _terminalCommand.Value = "";
        AppendTerminalLine(Tf("terminal.command", command), false);
        _terminalRunning.Value = true;
        _terminalCts = new CancellationTokenSource();

        try
        {
            var exitCode = await _terminalRunner.RunAsync(
                command,
                _workspace.Value,
                (text, isError) => AppendTerminalLine(text, isError),
                _terminalCts.Token);
            AppendTerminalLine(Tf("terminal.exitCode", exitCode), exitCode != 0);
        }
        catch (OperationCanceledException)
        {
            AppendTerminalLine(T("terminal.cancelled"), true);
        }
        catch (Exception ex)
        {
            AppendTerminalLine(ex.Message, true);
        }
        finally
        {
            _terminalCts?.Dispose();
            _terminalCts = null;
            _terminalRunning.Value = false;
        }
    }

    private void AppendTerminalLine(string text, bool isError) =>
        _terminalLines.Update(list =>
        {
            list.Add(new TerminalLine(text, isError));
            return list.Count > 500 ? list.Skip(list.Count - 500).ToList() : list;
        });

    public void ResumeSession(string id)
    {
        if (_busy.Value) return;
        _ = ResumeSessionAsync(id);
    }

    public async Task ResumeSessionAsync(string id)
    {
        if (_serverMode.Value)
        {
            if (_client is null) return;
            var remote = await _client.Session.GetAsync(id);
            if (remote is null)
            {
                _status.Value = Tf("status.sessionNotFound", id);
                return;
            }
            _session = remote;
            _mode.Value = remote.AgentKind;
            _modelName = remote.Model ?? _modelName;
            _sessionId.Value = remote.Id;
            UpdatePrompt();
            RebuildLines();
            _status.Value = Tf("status.sessionRestored", remote.Id, remote.Messages.Count);
            return;
        }

        if (_store is null) return;
        var loaded = await _store.LoadAsync(id);
        if (loaded is null)
        {
            _status.Value = Tf("status.sessionNotFound", id);
            return;
        }

        _session = loaded;
        _mode.Value = loaded.AgentKind;
        _modelName = loaded.Model ?? _modelName;
        _sessionId.Value = loaded.Id;
        UpdatePrompt();
        RebuildLines();
        _status.Value = Tf("status.sessionRestored", loaded.Id, loaded.Messages.Count);
    }

    public void RebuildLines()
    {
        if (_session is null)
        {
            _lines.Value = [];
            _streamingLineId = null;
            return;
        }

        var list = new List<ChatLine>();
        foreach (var message in _session.Messages)
        {
            if (message.Role == ChatRole.System || string.IsNullOrWhiteSpace(message.Content))
                continue;
            var role = message.Role switch
            {
                ChatRole.User => "user",
                ChatRole.Assistant => "assistant",
                ChatRole.Tool => "tool",
                _ => "system",
            };
            list.Add(new ChatLine(Guid.NewGuid().ToString("N"), role, message.Content!));
        }
        _lines.Value = list;
        _streamingLineId = null;
    }

    public void RefreshPermissionRules()
    {
        _permissionRules.Value = _permissionRuleStore?.List().ToList() ?? [];
    }

    public void AddPermissionRule()
    {
        var tool = _permTool.Value.Trim();
        var pattern = _permPattern.Value.Trim();
        if (tool.Length == 0 || pattern.Length == 0)
        {
            _status.Value = T("perm.invalid");
            return;
        }
        if (!PermissionService.TryParse(_permBehavior.Value, out var behavior))
            behavior = PermissionBehavior.Ask;

        _permissionRuleStore?.Add(tool, pattern, behavior);
        _permTool.Value = "";
        _permPattern.Value = "";
        RefreshPermissionRules();
        _status.Value = T("perm.added");
    }

    public void RemovePermissionRule(string id)
    {
        _permissionRuleStore?.Remove(id);
        RefreshPermissionRules();
    }

    public void CyclePermissionBehavior()
    {
        _permBehavior.Value = _permBehavior.Value switch
        {
            "allow" => "ask",
            "ask" => "deny",
            _ => "allow",
        };
    }

    public void ExecuteSlashCommand(string command)
    {
        if (!SlashCommandCatalog.TryParse(command, out var name, out var args)) return;

        switch (name)
        {
            case "/help":
                foreach (var cmd in SlashCommandCatalog.All)
                    AppendLine("system", Tf("slash.helpLine", cmd.Usage, T(cmd.DescriptionKey)));
                break;
            case "/clear":
                _lines.Value = [];
                _streamingLineId = null;
                _status.Value = T("slash.cleared");
                break;
            case "/new":
                NewSession();
                break;
            case "/mode":
                if (args.Equals("build", StringComparison.OrdinalIgnoreCase)) SetMode(AgentKind.Build);
                else if (args.Equals("plan", StringComparison.OrdinalIgnoreCase)) SetMode(AgentKind.Plan);
                else _status.Value = T("slash.modeUsage");
                break;
            case "/terminal":
                ToggleTerminal();
                break;
            case "/settings":
                OpenSettings();
                break;
            case "/permissions":
                OpenSettings();
                SelectSettingsTab("permissions");
                break;
            case "/status":
                _status.Value = Tf("slash.statusLine",
                    Truncate(_sessionId.Value, 8),
                    ModeLabel,
                    Model,
                    _queuedCount.Value);
                break;
            case "/export":
                ExportSession();
                break;
            default:
                _status.Value = Tf("slash.unknown", name);
                break;
        }
    }

    private void ExportSession()
    {
        if (_session is null || _session.Messages.Count == 0)
        {
            _status.Value = T("slash.exportEmpty");
            return;
        }
        try
        {
            var dir = Path.Combine(_workspace.Value, ".opencode-net", "exports");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"session-{_session.Id[..8]}.md");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# {_session.Title}");
            sb.AppendLine();
            foreach (var message in _session.Messages)
            {
                if (message.Role == ChatRole.System) continue;
                sb.AppendLine($"## {message.Role}");
                sb.AppendLine(message.Content ?? "");
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString());
            _status.Value = Tf("slash.exportSaved", path);
        }
        catch (Exception ex)
        {
            _status.Value = Tf("slash.exportFailed", ex.Message);
        }
    }

    public void Send()
    {
        var text = _draft.Value.Trim();
        if (text.Length == 0) return;

        // 斜杠命令是本地命令，无需模型就绪即可执行。
        if (text.StartsWith('/'))
        {
            _draft.Value = "";
            ExecuteSlashCommand(text);
            return;
        }

        if (!_serverMode.Value && (_loop is null || _session is null || _store is null || _systemPrompt is null))
        {
            _status.Value = T("status.notReady");
            return;
        }
        if (_serverMode.Value && _client is null)
        {
            _status.Value = T("status.notReady");
            return;
        }

        _draft.Value = "";

        var delivery = _followUp.Value == "queue" ? RunDelivery.Queue : RunDelivery.Steer;
        _ = _coordinator.SubmitAsync("desktop", text, delivery);
        UpdateQueuedCount();
        _status.Value = delivery == RunDelivery.Queue
            ? Tf("status.queued", _queuedCount.Value)
            : T("status.steered");
    }

    private async Task HandleRunRequestAsync(RunRequest request, CancellationToken cancellationToken)
    {
        UpdateQueuedCount();
        if (_serverMode.Value)
            await RunRemoteTurnAsync(request.Text, cancellationToken);
        else
            await RunTurnAsync(request.Text, cancellationToken);
        UpdateQueuedCount();
    }

    private void UpdateQueuedCount() => _queuedCount.Value = _coordinator.PendingCount("desktop");

    public async Task RunTurnAsync(string input, CancellationToken externalToken = default)
    {
        _busy.Value = true;
        _status.Value = T("status.running");
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);

        AppendLine("user", input);
        if (string.IsNullOrWhiteSpace(_session!.Title))
            _session.Title = Truncate(input, 48);
        _session.Model = _modelName;
        _session.Messages.Add(ChatMessage.User(input));

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await _loop!.RunAsync(
                _session,
                _mode.Value,
                _systemPrompt!,
                AskPermissionAsync,
                OnEvent,
                _runCts.Token);

            AppendLine("system",
                Tf("status.completed", result.Steps, result.TotalUsage.InputTokens, result.TotalUsage.OutputTokens, sw.Elapsed.TotalSeconds));
            if (result.HitMaxSteps || result.Failed)
                AppendLine("system", result.FinalText);

            await _store!.SaveAsync(_session);
            RefreshSessions();
            _status.Value = result.Failed
                ? T("status.failed")
                : result.HitMaxSteps
                    ? T("status.maxSteps")
                    : T("status.readyShort");
        }
        catch (OperationCanceledException)
        {
            AppendLine("system", T("status.cancelled"));
            _status.Value = T("status.cancelled");
        }
        catch (Exception ex)
        {
            AppendLine("system", Tf("status.runErrorDetail", ex.Message));
            _status.Value = T("status.runError");
        }
        finally
        {
            _busy.Value = false;
            _runCts?.Dispose();
            _runCts = null;
            _pendingPermission.Value = null;
            _permissionTcs = null;
            _streamingLineId = null;
        }
    }

    private async Task RunRemoteTurnAsync(string input, CancellationToken externalToken = default)
    {
        _busy.Value = true;
        _status.Value = T("status.running");
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        AppendLine("user", input);
        var sawAssistant = false;
        var sw = Stopwatch.StartNew();

        try
        {
            var listener = ListenRemoteEventsAsync(_runCts.Token, () => sawAssistant = true);

            if (string.IsNullOrWhiteSpace(_sessionId.Value))
            {
                var created = await _client!.Session.CreateAsync(ModeShort(_mode.Value), _modelNameText.Value, _runCts.Token);
                _session = created;
                _sessionId.Value = created.Id;
            }

            var result = await _client!.Session.PromptAsync(_sessionId.Value, input, ModeShort(_mode.Value), _runCts.Token);
            await Task.Delay(120, _runCts.Token); // 让 SSE 事件先于完成行落盘

            if (!sawAssistant && !string.IsNullOrWhiteSpace(result.FinalText))
                AppendLine("assistant", result.FinalText);

            AppendLine("system", Tf("status.completed", result.Steps, result.TotalUsage.InputTokens, result.TotalUsage.OutputTokens, sw.Elapsed.TotalSeconds));
            await RefreshSessionsRemoteAsync();
            _status.Value = result.Failed
                ? T("status.failed")
                : result.HitMaxSteps
                    ? T("status.maxSteps")
                    : T("status.readyShort");
        }
        catch (OperationCanceledException)
        {
            AppendLine("system", T("status.cancelled"));
            _status.Value = T("status.cancelled");
        }
        catch (Exception ex)
        {
            AppendLine("system", Tf("status.runErrorDetail", ex.Message));
            _status.Value = T("status.runError");
        }
        finally
        {
            _runCts?.Cancel();
            _busy.Value = false;
            _runCts?.Dispose();
            _runCts = null;
            _pendingPermission.Value = null;
            _permissionTcs = null;
            _streamingLineId = null;
        }
    }

    private async Task ListenRemoteEventsAsync(CancellationToken cancellationToken, Action onAssistant)
    {
        if (_client is null) return;
        try
        {
            await foreach (var json in _client.Event.SubscribeAsync(cancellationToken: cancellationToken))
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var typeNode)) continue;
                var type = typeNode.GetString();
                if (type is null || !root.TryGetProperty("payload", out var payload)) continue;

                switch (type)
                {
                    case EventCatalog.StepStarted:
                        _streamingLineId = null;
                        AppendLine("system", Tf("status.step", GetInt(payload, "step")));
                        break;
                    case EventCatalog.AssistantDelta:
                        AppendOrUpdateAssistantDelta(GetString(payload, "text"));
                        break;
                    case EventCatalog.AssistantMessage:
                        _streamingLineId = null;
                        var text = GetString(payload, "text");
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            AppendLine("assistant", text);
                            onAssistant();
                        }
                        break;
                    case EventCatalog.ToolCallStarted:
                        _streamingLineId = null;
                        var args = GetString(payload, "args");
                        AppendLine("tool", Tf("status.toolStart", GetString(payload, "name"), args), Truncate(args, 600));
                        break;
                    case EventCatalog.ToolCallFinished:
                        _streamingLineId = null;
                        var output = GetString(payload, "output");
                        AppendLine("tool", Tf("status.toolFinish", GetString(payload, "name"), GetBool(payload, "isError") ? T("status.errorTool") : T("status.doneTool"), output), output);
                        break;
                    case EventCatalog.ContextCompacted:
                        _streamingLineId = null;
                        AppendLine("system", Tf("status.compacted", GetInt(payload, "removedToolOutputs")));
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* SSE 断线不阻断主流程，PromptResult 仍会返回最终文本 */ }
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : "";

    private static int GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : 0;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public void OnEvent(AgentEvent ev)
    {
        switch (ev)
        {
            case StepStarted step:
                _streamingLineId = null;
                AppendLine("system", Tf("status.step", step.Step));
                break;
            case AssistantDelta delta:
                AppendOrUpdateAssistantDelta(delta.Text);
                break;
            case AssistantMessage message:
                _streamingLineId = null;
                if (!string.IsNullOrWhiteSpace(message.Text))
                    AppendLine("assistant", message.Text);
                break;
            case ToolCallStarted started:
                _streamingLineId = null;
                AppendLine("tool", Tf("status.toolStart", started.Name, ToolInputs.Truncate(started.ArgsJson, 180)), ToolInputs.Truncate(started.ArgsJson, 600));
                break;
            case ToolCallFinished finished:
                _streamingLineId = null;
                AppendLine("tool", Tf("status.toolFinish", finished.Name, finished.IsError ? T("status.errorTool") : T("status.doneTool"), finished.OutputPreview), finished.OutputPreview);
                break;
            case ContextCompacted compacted:
                _streamingLineId = null;
                AppendLine("system", Tf("status.compacted", compacted.RemovedToolOutputs));
                break;
        }
    }

    public void AppendOrUpdateAssistantDelta(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (_streamingLineId is { } id)
        {
            _lines.Update(list =>
            {
                var line = list.FirstOrDefault(l => l.Id == id);
                if (line is not null)
                    line.AppendText(text);
                return TrimLines(list);
            });
            return;
        }

        var newId = Guid.NewGuid().ToString("N");
        _streamingLineId = newId;
        _lines.Update(list => TrimLines(new List<ChatLine>(list)
        {
            new(newId, "assistant", text),
        }));
    }

    public Task<PermissionDecision> AskPermissionAsync(PermissionRequest request)
    {
        if (_autoAcceptPermissions.Value)
        {
            AppendLine("system", Tf("status.autoAccepted", request.ToolName, ToolInputs.Truncate(request.Fingerprint, 180)));
            return Task.FromResult(PermissionDecision.Allow);
        }

        _permissionTcs = new TaskCompletionSource<PermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPermission.Value = request;
        _status.Value = T("status.waitingPermission");
        return _permissionTcs.Task;
    }

    public void ResolvePermission(PermissionDecision decision)
    {
        _pendingPermission.Value = null;
        var tcs = _permissionTcs;
        _permissionTcs = null;
        tcs?.TrySetResult(decision);
        _status.Value = T("status.running");
    }

    public void CancelRun()
    {
        if (!_busy.Value) return;
        if (_pendingPermission.Value is not null)
            ResolvePermission(PermissionDecision.Deny);
        _ = _coordinator.CancelAsync("desktop");
        _runCts?.Cancel();
        _queuedCount.Value = 0;
        _status.Value = T("status.cancelling");
    }

    public void AppendLine(string role, string text) => AppendLine(role, text, null);

    public void AppendLine(string role, string text, string? detail)
    {
        _lines.Update(list => TrimLines(new List<ChatLine>(list)
        {
            new(Guid.NewGuid().ToString("N"), role, text, detail),
        }));
    }

    public static List<ChatLine> TrimLines(List<ChatLine> list) =>
        list.Count > 500 ? list.Skip(list.Count - 500).ToList() : list;

    public static bool IsLocalEndpoint(string baseUrl) =>
        baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
        || baseUrl.Contains("127.0.0.1", StringComparison.Ordinal);

    public static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
