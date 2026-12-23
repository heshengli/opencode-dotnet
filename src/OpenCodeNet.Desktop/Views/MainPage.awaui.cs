using AwAUI.Themes.Fluent;
using AwAUI.UI;
using OpenCodeNet.AwaUI.AntDesign;
using OpenCodeNet.Desktop.ViewModels;

namespace OpenCodeNet.Desktop.Views;

public partial class MainPage
{
    public MainViewModel Vm { get; }

    public MainPage()
    {
        Vm = new MainViewModel(
            theme => ApplyTheme(theme),
            () => Root?.Host?.Platform?.Clipboard,
            () => Root?.Host?.TopLevel);
        App.MainVm = Vm;
        Vm.Initialize();
    }

    private void ApplyTheme(string theme)
    {
        if (Root is { } root)
        {
            var dark = theme == "dark";
            FluentTheme.SetVariant(root, dark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
            AntDesignTheme.SetDark(root.Host?.Root, dark);
            var tokens = ThemeCatalog.TokensFor(Vm.ThemePalette, dark);
            if (root.Host?.TopLevel is { } topWindow)
            {
                topWindow.Theme = dark
                    ? AwAUI.Platform.WindowTheme.Dark
                    : AwAUI.Platform.WindowTheme.Light;
                if (tokens.TryGetValue("--aw-surface", out var titleColor) && AwAUI.Color.TryParse(titleColor, out var tc))
                    topWindow.TitleBarColor = tc;
                if (tokens.TryGetValue("--aw-text", out var textColor) && AwAUI.Color.TryParse(textColor, out var ttc))
                    topWindow.TitleBarTextColor = ttc;
            }
            var rootElement = root.Host?.Root?.RootElement;
            if (rootElement is not null)
            {
                // 全局主题色板：覆盖 --ant-* token，整个窗体颜色实时联动
                foreach (var (key, value) in ThemeCatalog.TokensFor(Vm.ThemePalette, dark))
                    rootElement.SetStyleOverride(key, value);
                var size = Vm.FontSize + "px";
                rootElement.SetStyleOverride("font-size", size);
                rootElement.SetStyleOverride("--ant-font-size", size);
                if (Vm.ReduceMotion)
                    rootElement.SetStyleOverride("transition-duration", "0ms");
            }
        }
    }
}
