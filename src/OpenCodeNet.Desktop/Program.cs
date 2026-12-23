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
        App.Host = host;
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
        // 自绘标题栏与菜单栏：完全由主题色板控制，不再使用系统默认标题栏/原生菜单
        if (host.TopLevel is { } topWindow)
        {
            topWindow.Decorations = WindowDecorations.None;
            topWindow.NonClientHitTest = point => WindowChrome.HitTest(point, topWindow.ClientSize);
        }
    })
    .Run<App>(args);

namespace OpenCodeNet.Desktop
{
    public sealed class App : Application
    {
        public static MainViewModel? MainVm { get; set; }
        public static AwAUI.UI.UIHost? Host { get; set; }

        protected override Node CreateMainView() => new MainPage();

        protected override void ConfigureMainWindow(WindowOptions options)
        {
            options.Title = "OpenCodeNet";
            options.Size = new Size(1180, 760);
            options.Decorations = WindowDecorations.None;
            var ws = Environment.GetEnvironmentVariable("OPENCODE_NET_WORKSPACE");
            ws = string.IsNullOrWhiteSpace(ws) ? Environment.CurrentDirectory : Path.GetFullPath(ws);
            options.Theme = DesktopSettingsStore.Load(ws).Theme == "dark"
                ? WindowTheme.Dark : WindowTheme.Light;
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "opencodenet-icon-64.png");
            if (File.Exists(iconPath)) options.Icon = AwAUI.Imaging.ImageDecoder.Load(iconPath);
        }
    }
}
