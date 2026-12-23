using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace OpenCodeNet.Desktop;

/// <summary>
/// 自绘窗体边框交互（对齐 OpenCode 无系统标题栏一体化窗体）：
/// 标题栏空白区可拖动、窗口四边可缩放、其余区域交给自绘按钮处理。
/// </summary>
public static class WindowChrome
{
    /// <summary>窗口可缩放边缘宽度。</summary>
    private const double ResizeBorder = 6;

    public static WindowHitTestKind HitTest(Point point, Size clientSize)
    {
        var x = point.X;
        var y = point.Y;
        var w = clientSize.Width;
        var h = clientSize.Height;

        // 四角优先
        if (x < ResizeBorder && y < ResizeBorder) return WindowHitTestKind.ResizeNorthWest;
        if (x >= w - ResizeBorder && y < ResizeBorder) return WindowHitTestKind.ResizeNorthEast;
        if (x < ResizeBorder && y >= h - ResizeBorder) return WindowHitTestKind.ResizeSouthWest;
        if (x >= w - ResizeBorder && y >= h - ResizeBorder) return WindowHitTestKind.ResizeSouthEast;

        // 四边
        if (y < ResizeBorder) return WindowHitTestKind.ResizeNorth;
        if (y >= h - ResizeBorder) return WindowHitTestKind.ResizeSouth;
        if (x < ResizeBorder) return WindowHitTestKind.ResizeWest;
        if (x >= w - ResizeBorder) return WindowHitTestKind.ResizeEast;

        // 其余（含自绘标题栏）全部交给客户端 UI，拖动由 BeginDragMove 显式触发，
        // 避免返回 Caption 导致自绘菜单/按钮点击被系统非客户区吞掉。
        return WindowHitTestKind.Client;
    }
}
