using System.Collections.Generic;
using System.Linq;

namespace OpenCodeNet.Desktop;

/// <summary>
/// OpenCode 外观主题色板（对齐 OpenCode desktop 的 theme picker）。
/// 每个色板给出 3 个色板预览色与一组全局 --ant-* token 覆盖，实现整个窗体的颜色主题控制。
/// </summary>
public sealed record ThemePalette(
    string Id,
    string Name,
    string SwatchBg,
    string SwatchAccent,
    string SwatchBorder,
    IReadOnlyDictionary<string, string> DarkTokens,
    IReadOnlyDictionary<string, string> LightTokens);

public static class ThemeCatalog
{
    private static Dictionary<string, string> Tokens(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    private static IReadOnlyDictionary<string, string> Dark(
        string bg, string elevated, string layout, string subtle, string primary, string border, string text) =>
        Tokens(
            // Ant Design 组件 token
            ("--ant-color-bg-container", bg),
            ("--ant-color-bg-elevated", elevated),
            ("--ant-color-bg-layout", layout),
            ("--ant-color-bg-subtle", subtle),
            ("--ant-color-primary", primary),
            ("--ant-color-primary-text", primary),
            ("--ant-color-link", primary),
            ("--ant-color-border", border),
            ("--ant-color-border-secondary", border),
            ("--ant-color-text", text),
            ("--ant-color-text-heading", text),
            ("--ant-color-fill-tertiary", "rgba(255,255,255,0.08)"),
            ("--ant-color-fill-secondary", "rgba(255,255,255,0.12)"),
            // Fluent 窗体 token（覆盖整个窗体）
            ("--aw-bg", layout),
            ("--aw-surface", elevated),
            ("--aw-surface-subtle", subtle),
            ("--aw-control", subtle),
            ("--aw-border", border),
            ("--aw-control-edge", border),
            ("--aw-text", text),
            ("--aw-text-muted", "rgba(255,255,255,0.55)"),
            ("--aw-accent", primary),
            ("--aw-accent-hover", primary),
            ("--aw-accent-pressed", primary),
            ("--aw-accent-text", "#ffffff"));

    private static IReadOnlyDictionary<string, string> Light(
        string bg, string elevated, string layout, string subtle, string primary, string border, string text) =>
        Tokens(
            // Ant Design 组件 token
            ("--ant-color-bg-container", bg),
            ("--ant-color-bg-elevated", elevated),
            ("--ant-color-bg-layout", layout),
            ("--ant-color-bg-subtle", subtle),
            ("--ant-color-primary", primary),
            ("--ant-color-primary-text", primary),
            ("--ant-color-link", primary),
            ("--ant-color-border", border),
            ("--ant-color-border-secondary", border),
            ("--ant-color-text", text),
            ("--ant-color-text-heading", text),
            ("--ant-color-fill-tertiary", "rgba(0,0,0,0.04)"),
            ("--ant-color-fill-secondary", "rgba(0,0,0,0.06)"),
            // Fluent 窗体 token（覆盖整个窗体）
            ("--aw-bg", layout),
            ("--aw-surface", elevated),
            ("--aw-surface-subtle", subtle),
            ("--aw-control", subtle),
            ("--aw-border", border),
            ("--aw-control-edge", border),
            ("--aw-text", text),
            ("--aw-text-muted", "rgba(0,0,0,0.55)"),
            ("--aw-accent", primary),
            ("--aw-accent-hover", primary),
            ("--aw-accent-pressed", primary),
            ("--aw-accent-text", "#ffffff"));

    public static IReadOnlyList<ThemePalette> All { get; } =
    [
        new("palenight", "Palenight", "#292d3e", "#c792ea", "#434c5e",
            Dark("#292d3e", "#343a50", "#1e2230", "#30354a", "#c792ea", "#434c5e", "#e6e8f0"),
            Light("#f7f6fb", "#ffffff", "#eeecf6", "#f2f0f9", "#8b5cf6", "#dcd7ec", "#2a2740")),
        new("polamdres", "Polamdres", "#1e1e2e", "#a6accd", "#3a3d5c",
            Dark("#1e1e2e", "#27293d", "#151725", "#23253a", "#a6accd", "#3a3d5c", "#e5e9f0"),
            Light("#f4f5fb", "#ffffff", "#eaecf6", "#eef0f9", "#5c6bc0", "#d5d9e8", "#23263c")),
        new("rose-pine", "Rose Pine", "#191724", "#ebbcba", "#403d52",
            Dark("#191724", "#1f1d2e", "#110f1a", "#1e1b2b", "#ebbcba", "#403d52", "#e0def4"),
            Light("#faf4ed", "#fffaf3", "#f2e9e1", "#f6ede4", "#b4637a", "#ded3cd", "#575279")),
        new("sakura", "Sakura", "#1c1a24", "#f2a6c6", "#413b52",
            Dark("#1c1a24", "#252230", "#14121b", "#221f2c", "#f2a6c6", "#413b52", "#f4eaf2"),
            Light("#fdf4f8", "#ffffff", "#f9e9f0", "#fbf0f5", "#d9669b", "#ecd5e0", "#4a3545")),
        new("shades-of-purple", "Shades of Purple", "#2d2b55", "#fad000", "#4d4b7a",
            Dark("#2d2b55", "#363469", "#221f42", "#323060", "#fad000", "#4d4b7a", "#f2f1ff"),
            Light("#f7f6ff", "#ffffff", "#eeecfa", "#f2f0fc", "#7c5cbf", "#dcd6ef", "#332e5c")),
        new("solarized", "Solarized", "#002b36", "#268bd2", "#586e75",
            Dark("#002b36", "#073642", "#001b21", "#03323e", "#268bd2", "#586e75", "#eee8d5"),
            Light("#fdf6e3", "#eee8d5", "#f5eeda", "#faf3e0", "#268bd2", "#d3cbb8", "#586e75")),
        new("synthwave-84", "Synthwave '84", "#241b2f", "#ff7edb", "#5a4166",
            Dark("#241b2f", "#302340", "#191222", "#2b2038", "#ff7edb", "#5a4166", "#f8f2ff"),
            Light("#fbf4ff", "#ffffff", "#f4e9fb", "#f8effd", "#c026a8", "#e5d2ee", "#3a2148")),
        new("tokyonight", "TokyoNight", "#1a1b26", "#7aa2f7", "#414868",
            Dark("#1a1b26", "#24283b", "#11121a", "#1f2335", "#7aa2f7", "#414868", "#c0caf5"),
            Light("#f4f6fc", "#ffffff", "#e9edf8", "#eef1fa", "#3451d1", "#d0d7e8", "#282d4a")),
        new("vercel", "Vercel", "#000000", "#0070f3", "#333333",
            Dark("#000000", "#111111", "#000000", "#0a0a0a", "#0070f3", "#333333", "#ededed"),
            Light("#ffffff", "#fafafa", "#f5f5f5", "#fafafa", "#0070f3", "#eaeaea", "#171717")),
        new("vesper", "Vesper", "#101010", "#e0a96d", "#3a3a3a",
            Dark("#101010", "#1a1a1a", "#080808", "#151515", "#e0a96d", "#3a3a3a", "#e5e2de"),
            Light("#faf8f5", "#ffffff", "#f2eee8", "#f6f2ec", "#a86e35", "#e0d8cd", "#2c2721")),
        new("vscode", "VS Code", "#1e1e1e", "#007acc", "#3c3c3c",
            Dark("#1e1e1e", "#252526", "#181818", "#2d2d2d", "#007acc", "#3c3c3c", "#cccccc"),
            Light("#ffffff", "#f3f3f3", "#f8f8f8", "#f5f5f5", "#007acc", "#e0e0e0", "#1e1e1e")),
    ];

    public static ThemePalette Get(string? id) =>
        All.FirstOrDefault(p => p.Id == id) ?? All.Last();

    /// <summary>按深浅模式返回该色板的全局 token 覆盖。</summary>
    public static IReadOnlyDictionary<string, string> TokensFor(string? paletteId, bool dark)
    {
        var palette = Get(paletteId);
        return dark ? palette.DarkTokens : palette.LightTokens;
    }
}
