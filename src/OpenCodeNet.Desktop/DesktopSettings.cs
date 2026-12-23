using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OpenCodeNet.Desktop;

/// <summary>
/// OpenCodeNet Desktop 的本地偏好设置。故意保持简单 JSON，便于学习 Harness 的配置分层：
/// Core 不知道 UI，Desktop 自己持久化外观与交互偏好。
/// </summary>
public sealed class DesktopSettings
{
    public string Theme { get; set; } = "dark";
    /// <summary>配色方案：system / light / dark（对齐 OpenCode 外观页）。</summary>
    public string ColorScheme { get; set; } = "dark";
    /// <summary>主题色板 ID（见 ThemeCatalog），默认 VS Code。</summary>
    public string ThemePalette { get; set; } = "vscode";
    public string ScreenReader { get; set; } = "auto";
    public string Layout { get; set; } = "sidebar";
    public string Language { get; set; } = "zh-CN";
    public string NewSessionLocation { get; set; } = "current-project";
    public string Worktree { get; set; } = "default";
    public bool AutoAcceptPermissions { get; set; }
    public bool ShowAgents { get; set; } = true;
    public string FollowUpBehavior { get; set; } = "steer";
    public bool ServerMode { get; set; }
    public string ServerUrl { get; set; } = "http://127.0.0.1:4096";

    // 通用偏好补全（参考 OpenCode General / Preferences）
    public int FontSize { get; set; } = 14;
    public string SidebarSort { get; set; } = "recent";
    public bool ReduceMotion { get; set; }
    public bool SmoothTimeline { get; set; } = true;
    public bool ScrollToBottomOnSubmit { get; set; } = true;
    public bool WrapCodeBlocks { get; set; } = true;
    public bool FileLinks { get; set; } = true;
    public bool ShowTimestamps { get; set; }
    public bool Sounds { get; set; } = true;
    public bool KeepBackgroundService { get; set; }
    public bool CloseToTray { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public bool SpellCheck { get; set; }
    public bool TerminalOptionAsMeta { get; set; }
    public bool PinchZoom { get; set; } = true;

    // 模型页偏好（对齐 OpenCode desktop 模型设置）
    public string TitleGenerationModel { get; set; } = "auto";
    public List<string> DisabledModels { get; set; } = [];

    // 侧边栏会话/项目操作（对齐 Trae：置顶与归档）
    public List<string> PinnedSessions { get; set; } = [];
    public List<string> ArchivedSessions { get; set; } = [];
}

public static class DesktopSettingsStore
{
    private const string FileName = "desktop-settings.json";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string GetPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, ".opencode-net", FileName);

    public static DesktopSettings Load(string workspaceRoot)
    {
        var path = GetPath(workspaceRoot);
        if (!File.Exists(path)) return new DesktopSettings();

        try
        {
            return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(path), JsonOpts) ?? new DesktopSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new DesktopSettings();
        }
    }

    public static void Save(string workspaceRoot, DesktopSettings settings)
    {
        Directory.CreateDirectory(Path.Combine(workspaceRoot, ".opencode-net"));
        var path = GetPath(workspaceRoot);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }
}
