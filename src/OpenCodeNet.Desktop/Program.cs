using System;
using System.Globalization;
using System.IO;
using System.Linq;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using OpenCodeNet.AwaUI.AntDesign;
using OpenCodeNet.Desktop;
using OpenCodeNet.Desktop.Services;
using OpenCodeNet.Desktop.ViewModels;
using OpenCodeNet.Desktop.Views;

var workspace = Environment.GetEnvironmentVariable("OPENCODE_NET_WORKSPACE");
workspace = string.IsNullOrWhiteSpace(workspace) ? Environment.CurrentDirectory : Path.GetFullPath(workspace);
var settings = DesktopSettingsStore.Load(workspace);
var startDark = settings.Theme == "dark";
var cultureName = settings.Language switch
{
    "en" => "en-US",
    _ => "zh-CN",
};
CultureInfo.DefaultThreadCurrentCulture = new CultureInfo(cultureName);
CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo(cultureName);

// 注册 opencodenet:// 协议，供 Console 设备码登录后回调打开
ProtocolRegistrar.EnsureRegistered();
foreach (var arg in args)
{
    if (arg.Contains(OpenCodeFreeClient.UrlScheme + "://", StringComparison.OrdinalIgnoreCase))
        OpenCodeCallbackSink.Push(arg);
}

return AwAppBuilder.Create()
    .UseSingleInstance("OpenCodeNet.Desktop", activation =>
    {
        // 二次启动（含协议回调）转发给已运行主实例
        var url = activation.Arguments.FirstOrDefault(a => a.Contains(OpenCodeFreeClient.UrlScheme + "://", StringComparison.OrdinalIgnoreCase));
        if (url is not null) OpenCodeCallbackSink.Push(url);
    }, activateMainWindow: true)
    .ConfigureHost(host =>
    {
        FluentTheme.SetVariant(
            host.Root,
            startDark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        AntDesignTheme.SetDark(host.Root, startDark);
        var rootElement = host.Root?.RootElement;
        if (rootElement is not null)
        {
            foreach (var (key, value) in ThemeCatalog.TokensFor(settings.ThemePalette, startDark))
                rootElement.SetStyleOverride(key, value);
            rootElement.SetStyleOverride("font-size", settings.FontSize + "px");
            rootElement.SetStyleOverride("--ant-font-size", settings.FontSize + "px");
        }
        WindowMenu.Install(host);
        // 系统标题栏 / 菜单栏跟随主题色板，避免浅色系统菜单与深色窗体割裂
        var tokens = ThemeCatalog.TokensFor(settings.ThemePalette, startDark);
        if (host.TopLevel is { } topWindow)
        {
            if (tokens.TryGetValue("--aw-surface", out var titleColor) && AwAUI.Color.TryParse(titleColor, out var tc))
                topWindow.TitleBarColor = tc;
            if (tokens.TryGetValue("--aw-text", out var textColor) && AwAUI.Color.TryParse(textColor, out var ttc))
                topWindow.TitleBarTextColor = ttc;
        }
    })
    .Run<App>(args);

namespace OpenCodeNet.Desktop
{
    public sealed class App : Application
    {
        public static MainViewModel? MainVm { get; set; }

        protected override Node CreateMainView() => new MainPage();

        protected override void ConfigureMainWindow(WindowOptions options)
        {
            options.Title = "OpenCodeNet";
            options.Size = new Size(1180, 760);
            var ws = Environment.GetEnvironmentVariable("OPENCODE_NET_WORKSPACE");
            ws = string.IsNullOrWhiteSpace(ws) ? Environment.CurrentDirectory : Path.GetFullPath(ws);
            options.Theme = DesktopSettingsStore.Load(ws).Theme == "dark"
                ? WindowTheme.Dark : WindowTheme.Light;
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "opencodenet-icon-64.png");
            if (File.Exists(iconPath)) options.Icon = AwAUI.Imaging.ImageDecoder.Load(iconPath);
        }
    }
}
