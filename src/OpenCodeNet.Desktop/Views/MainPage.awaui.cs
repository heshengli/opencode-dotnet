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
        Vm = new MainViewModel(theme => ApplyTheme(theme));
        Vm.Initialize();
    }

    private void ApplyTheme(string theme)
    {
        if (Root is { } root)
        {
            var dark = theme == "dark";
            FluentTheme.SetVariant(root, dark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
            AntDesignTheme.SetDark(root.Host?.Root, dark);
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
