using System;
using System.Globalization;
using System.IO;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using OpenCodeNet.AwaUI.AntDesign;
using OpenCodeNet.Desktop;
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

return AwAppBuilder.Create()
    .ConfigureHost(host =>
    {
        FluentTheme.SetVariant(
            host.Root,
            startDark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        AntDesignTheme.SetDark(host.Root, startDark);
    })
    .Run<App>(args);

namespace OpenCodeNet.Desktop
{
    public sealed class App : Application
    {
        protected override Node CreateMainView() => new MainPage();

        protected override void ConfigureMainWindow(WindowOptions options)
        {
            options.Title = "OpenCodeNet Desktop";
            options.Size = new Size(1180, 760);
        }
    }
}
