using AwAUI.UI;

namespace OpenCodeNet.AwaUI.AntDesign;

/// <summary>
/// Ant Design 主题切换辅助：在 UIRoot.RootElement 上设置 data-antd-theme 属性，
/// 触发 [data-antd-theme="dark"] 下的 --ant-* CSS 变量零销毁重计算
/// （对应 FluentTheme.SetVariant / ShadcnTheme.SetDark）。
/// </summary>
public static class AntDesignTheme
{
    public const string ThemeAttribute = "data-antd-theme";
    public const string DarkValue = "dark";
    public const string LightValue = "light";

    public static void SetDark(UIRoot? root, bool dark)
    {
        root?.RootElement?.SetAttributeOverride(ThemeAttribute, dark ? DarkValue : LightValue);
    }

    public static bool IsDark(UIRoot? root) =>
        root?.RootElement?.GetAttributeOverride(ThemeAttribute) == DarkValue;
}
