using System.Text.RegularExpressions;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCodeNet.Desktop;

namespace OpenCodeNet.Tests;

/// <summary>T3：Desktop 自绘 UI 纯逻辑边界（主题色板 / 供应商目录 / 菜单 / 窗体命中测试 / 国际化 / 设置与版本）。</summary>
public sealed class DesktopUiBoundaryTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void ThemeCatalog_All_HasUniqueIdsAndCompleteTokenSets()
    {
        Assert.Equal(11, ThemeCatalog.All.Count);
        Assert.Equal(ThemeCatalog.All.Count, ThemeCatalog.All.Select(p => p.Id).Distinct().Count());

        foreach (var p in ThemeCatalog.All)
        {
            Assert.StartsWith("#", p.SwatchBg);
            Assert.StartsWith("#", p.SwatchAccent);
            Assert.StartsWith("#", p.SwatchBorder);
            foreach (var tokens in new[] { p.DarkTokens, p.LightTokens })
            {
                Assert.Contains("--ant-color-bg-container", tokens.Keys);
                Assert.Contains("--ant-color-primary", tokens.Keys);
                Assert.Contains("--ant-color-text", tokens.Keys);
                Assert.Contains("--aw-bg", tokens.Keys);
                Assert.Contains("--aw-accent", tokens.Keys);
                Assert.Equal(25, tokens.Count);
            }
        }
    }

    [Fact]
    public void ThemeCatalog_Get_FallsBackToVscode_And_TokensForSelectsVariant()
    {
        var fallback = ThemeCatalog.Get(null);
        Assert.Equal("vscode", fallback.Id);
        Assert.Equal("vscode", ThemeCatalog.Get("no-such-theme").Id);
        Assert.Equal("tokyonight", ThemeCatalog.Get("tokyonight").Id);

        var dark = ThemeCatalog.TokensFor("tokyonight", true);
        var light = ThemeCatalog.TokensFor("tokyonight", false);
        Assert.Equal(ThemeCatalog.Get("tokyonight").DarkTokens, dark);
        Assert.Equal(ThemeCatalog.Get("tokyonight").LightTokens, light);
        Assert.NotEqual(dark["--ant-color-bg-container"], light["--ant-color-bg-container"]);
    }

    [Fact]
    public void ProviderCatalog_All_HasUniqueIdsAndDefaultModels()
    {
        Assert.Equal(ProviderCatalog.Custom, ProviderCatalog.All[^1]);
        Assert.Equal(ProviderCatalog.All.Count, ProviderCatalog.All.Select(p => p.Id).Distinct().Count());
        foreach (var p in ProviderCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
            Assert.Contains("://", p.BaseUrl);
            Assert.Contains(p.DefaultModel, p.Models);
        }
    }

    [Fact]
    public void ProviderCatalog_Get_And_Detect_HandleExactSubstringAndUnknown()
    {
        Assert.Equal("codebuddy", ProviderCatalog.Get("CODEBUDDY").Id);
        Assert.Equal("custom", ProviderCatalog.Get("unknown").Id);
        Assert.Equal("custom", ProviderCatalog.Detect(null).Id);
        Assert.Equal("codebuddy", ProviderCatalog.Detect("https://copilot.tencent.com/v2/").Id);
        Assert.Equal("custom", ProviderCatalog.Detect("https://api.openai.com/v1/extra").Id); // 精确匹配失败且无特殊子串规则
        Assert.Equal("codebuddy", ProviderCatalog.Detect("https://proxy.example/copilot.tencent.com/v2/chat").Id);
        Assert.Equal("opencode-free", ProviderCatalog.Detect("https://opencode.ai/zen/v1").Id);
        Assert.Equal("fake", ProviderCatalog.Detect("http://127.0.0.1:8765/v1").Id);
        Assert.Equal("ollama", ProviderCatalog.Detect("http://127.0.0.1:11434/v1").Id);
        Assert.Equal("vllm", ProviderCatalog.Detect("http://127.0.0.1:8000/v1").Id);
        Assert.Equal("custom", ProviderCatalog.Detect("https://localhost:9999/v1").Id);
    }

    [Fact]
    public void ProviderCatalog_PopularAndFreeModels_AreConsistent()
    {
        Assert.Equal(10, ProviderCatalog.Popular.Count);
        Assert.True(ProviderCatalog.Popular[0].Recommended);
        foreach (var hot in ProviderCatalog.Popular.Where(h => h.PresetId is not null))
            Assert.Equal(hot.PresetId, ProviderCatalog.Get(hot.PresetId).Id);

        var free = ProviderCatalog.FreeModels();
        Assert.Equal(ProviderCatalog.ModelDisplayNames.Count, free.Count);
        Assert.All(free, m => Assert.True(m.Free));
        Assert.Equal("Big Pickle", ProviderCatalog.ModelLabel("big-pickle"));
        Assert.Equal("custom-model", ProviderCatalog.ModelLabel("custom-model"));
        Assert.NotEmpty(ProviderCatalog.Integrations);
    }

    [Fact]
    public void WindowMenu_BuildGroups_HasFourGroupsAndExpectedGestures()
    {
        var groups = WindowMenu.BuildGroups();
        Assert.Equal(["文件(F)", "编辑(E)", "查看(V)", "帮助(H)"], groups.Select(g => g.Label));
        Assert.All(groups, g => Assert.NotEmpty(g.Items));
        Assert.Contains(groups[0].Items, i => i.Label == "设置..." && i.Gesture == "Ctrl + ,");
        Assert.Contains(groups[1].Items, i => i.Label == "复制" && i.Gesture == "Ctrl + C");
        Assert.Contains(groups[2].Items, i => i.Label == "命令面板" && i.Gesture == "Ctrl + K");
        Assert.Contains(groups[3].Items, i => i.Label == "关于");
        Assert.Contains(groups.SelectMany(g => g.Items), i => i.IsSeparator);
    }

    [Fact]
    public void WindowChrome_HitTest_DistinguishesCornersEdgesAndClient()
    {
        var size = new Size(800, 600);
        Assert.Equal(WindowHitTestKind.ResizeNorthWest, WindowChrome.HitTest(new Point(2, 2), size));
        Assert.Equal(WindowHitTestKind.ResizeNorthEast, WindowChrome.HitTest(new Point(798, 2), size));
        Assert.Equal(WindowHitTestKind.ResizeSouthWest, WindowChrome.HitTest(new Point(2, 598), size));
        Assert.Equal(WindowHitTestKind.ResizeSouthEast, WindowChrome.HitTest(new Point(798, 598), size));
        Assert.Equal(WindowHitTestKind.ResizeNorth, WindowChrome.HitTest(new Point(400, 2), size));
        Assert.Equal(WindowHitTestKind.ResizeSouth, WindowChrome.HitTest(new Point(400, 598), size));
        Assert.Equal(WindowHitTestKind.ResizeWest, WindowChrome.HitTest(new Point(2, 300), size));
        Assert.Equal(WindowHitTestKind.ResizeEast, WindowChrome.HitTest(new Point(798, 300), size));
        Assert.Equal(WindowHitTestKind.Client, WindowChrome.HitTest(new Point(400, 24), size));
    }

    [Fact]
    public void UiText_SupportedLanguagesAndFallbacks()
    {
        Assert.Equal(["zh-CN", "en"], UiText.SupportedLanguages);
        Assert.Equal("简体中文", UiText.LanguageLabel("zh-CN"));
        Assert.Equal("English", UiText.LanguageLabel("en"));
        Assert.Equal("简体中文", UiText.LanguageLabel("unknown"));

        Assert.Equal("新建会话", UiText.Get("zh-CN", "action.newSession"));
        Assert.Equal("New Session", UiText.Get("en", "action.newSession"));
        Assert.Equal("key.not.exists", UiText.Get("en", "key.not.exists"));
        Assert.Equal("新建会话", UiText.Get("xx", "action.newSession"));
        Assert.Equal("key.not.exists", UiText.Get("xx", "key.not.exists"));
    }

    [Fact]
    public void UiText_Format_ReplacesPlaceholders()
    {
        Assert.Contains(AppVersion.Display, UiText.Format("zh-CN", "about.version", AppVersion.Display));
        Assert.Contains(AppVersion.Display, UiText.Format("en", "about.version", AppVersion.Display));
        Assert.Contains("42", UiText.Format("en", "terminal.exitCode", 42));
    }

    [Fact]
    public void UiText_ZhAndEn_ShareSameKeySet()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot, "src", "OpenCodeNet.Desktop", "UiText.cs"));
        var zhPart = source.Split("private static readonly Dictionary<string, string> En = new()")[0]
            .Split("private static readonly Dictionary<string, string> Zh = new()")[1];
        var enPart = source.Split("private static readonly Dictionary<string, string> En = new()")[1];
        var keys = Regex.Matches(source, @"\[""([^""]+)""\]").Select(m => m.Groups[1].Value).ToList();

        var zhKeys = Regex.Matches(zhPart, @"\[""([^""]+)""\]").Select(m => m.Groups[1].Value).ToHashSet();
        var enKeys = Regex.Matches(enPart, @"\[""([^""]+)""\]").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(zhKeys, enKeys);
        Assert.True(zhKeys.Count > 400);
        Assert.Equal(890, keys.Count); // 中英各 445 条（含 1 条重复键）
    }

    [Fact]
    public void DesktopSettingsStore_HandlesMissingAndCorruptFiles()
    {
        using var ws = new TempDir();
        Assert.Equal(new DesktopSettings().Theme, DesktopSettingsStore.Load(ws.Root).Theme);
        Assert.Equal(Path.Combine(ws.Root, ".opencode-net", "desktop-settings.json"),
            DesktopSettingsStore.GetPath(ws.Root));

        ws.Write(".opencode-net/desktop-settings.json", "{broken-json");
        var recovered = DesktopSettingsStore.Load(ws.Root);
        Assert.Equal("dark", recovered.Theme);
        Assert.Equal("vscode", recovered.ThemePalette);
        Assert.Empty(recovered.PinnedSessions);
    }

    [Fact]
    public void DesktopSettings_RoundTripsThemeAndSessionLists()
    {
        using var ws = new TempDir();
        var s = new DesktopSettings
        {
            ColorScheme = "light",
            ThemePalette = "tokyonight",
            PinnedSessions = ["s1", "s2"],
            ArchivedSessions = ["old-1"],
        };
        DesktopSettingsStore.Save(ws.Root, s);
        var loaded = DesktopSettingsStore.Load(ws.Root);
        Assert.Equal("light", loaded.ColorScheme);
        Assert.Equal("tokyonight", loaded.ThemePalette);
        Assert.Equal(["s1", "s2"], loaded.PinnedSessions);
        Assert.Equal(["old-1"], loaded.ArchivedSessions);
        Assert.False(File.Exists(DesktopSettingsStore.GetPath(ws.Root) + ".tmp"));
    }

    [Fact]
    public void AppVersion_IsThreePartAndMatchesSingleSource()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppVersion.Current);
        Assert.Equal("v" + AppVersion.Current, AppVersion.Display);
        Assert.Equal(AppVersion.Current, File.ReadAllText(Path.Combine(RepoRoot, "VERSION")).Trim());
    }
}
