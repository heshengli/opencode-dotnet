using OpenCodeNet.Desktop;

namespace OpenCodeNet.Tests;

public sealed class PreferencesTests
{
    [Fact]
    public void Settings_RoundTripsAllGeneralPreferences()
    {
        using var ws = new TempDir();
        var settings = new DesktopSettings
        {
            FontSize = 18,
            SidebarSort = "manual",
            ReduceMotion = true,
            SmoothTimeline = false,
            ScrollToBottomOnSubmit = false,
            WrapCodeBlocks = false,
            FileLinks = false,
            ShowTimestamps = true,
            Sounds = false,
            KeepBackgroundService = true,
            CloseToTray = true,
            AutoCheckUpdates = false,
            SpellCheck = true,
            TerminalOptionAsMeta = true,
            PinchZoom = false,
        };

        DesktopSettingsStore.Save(ws.Root, settings);
        var loaded = DesktopSettingsStore.Load(ws.Root);

        Assert.Equal(18, loaded.FontSize);
        Assert.Equal("manual", loaded.SidebarSort);
        Assert.True(loaded.ReduceMotion);
        Assert.False(loaded.SmoothTimeline);
        Assert.False(loaded.ScrollToBottomOnSubmit);
        Assert.True(loaded.ShowTimestamps);
        Assert.True(loaded.KeepBackgroundService);
        Assert.True(loaded.CloseToTray);
        Assert.True(loaded.SpellCheck);
        Assert.True(loaded.TerminalOptionAsMeta);
        Assert.False(loaded.PinchZoom);
    }

    [Fact]
    public void Settings_DefaultValuesAreSensible()
    {
        var s = new DesktopSettings();
        Assert.Equal(14, s.FontSize);
        Assert.Equal("recent", s.SidebarSort);
        Assert.True(s.SmoothTimeline);
        Assert.True(s.WrapCodeBlocks);
        Assert.True(s.AutoCheckUpdates);
        Assert.False(s.ReduceMotion);
    }

    [Fact]
    public void Settings_RoundTripsModelPreferences()
    {
        using var ws = new TempDir();
        var settings = new DesktopSettings
        {
            TitleGenerationModel = "big-pickle",
            DisabledModels = ["flint-40b-free", "iceman-free"],
        };
        DesktopSettingsStore.Save(ws.Root, settings);
        var loaded = DesktopSettingsStore.Load(ws.Root);
        Assert.Equal("big-pickle", loaded.TitleGenerationModel);
        Assert.Equal(2, loaded.DisabledModels.Count);
        Assert.Contains("iceman-free", loaded.DisabledModels);

        var defaults = new DesktopSettings();
        Assert.Equal("auto", defaults.TitleGenerationModel);
        Assert.Empty(defaults.DisabledModels);
    }

    [Fact]
    public void NoSettingsComponent_HasStrayLeadingBrace()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dir = Path.Combine(repoRoot, "src", "OpenCodeNet.Desktop", "Components");
        foreach (var file in Directory.GetFiles(dir, "*.awaui"))
        {
            var first = File.ReadAllLines(file).FirstOrDefault()?.Trim() ?? "";
            Assert.NotEqual("{", first);
        }
    }
}
