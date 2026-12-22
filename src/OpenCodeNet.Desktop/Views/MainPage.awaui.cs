using AwAUI.Themes.Fluent;
using AwAUI.UI;
using OpenCode.AwaUI.AntDesign;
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
            FluentTheme.SetVariant(root, theme == "dark" ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
            AntDesignTheme.SetDark(root.Host?.Root, theme == "dark");
        }
    }
}
