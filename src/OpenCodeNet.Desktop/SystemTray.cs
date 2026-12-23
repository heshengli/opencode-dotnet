using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenCodeNet.Desktop;

/// <summary>
/// 系统托盘（独立隐藏消息窗口 + 标准 Win32 Shell_NotifyIconW）：
/// 不依赖 AwAUI 内部托盘实现，避免当前 Windows 11 下 AwAUI 托盘图标不渲染的问题。
/// 左键点击 / 右键菜单「打开界面」恢复窗体，右键「退出系统」才真正关闭应用。
/// </summary>
public sealed class SystemTray : IDisposable
{
    private const uint NIM_ADD = 0x0000;
    private const uint NIM_DELETE = 0x0002;
    private const uint NIF_MESSAGE = 0x0001;
    private const uint NIF_ICON = 0x0002;
    private const uint NIF_TIP = 0x0004;

    private const int WM_TRAYICON = 0x0400 + 1024; // WM_USER + 1024
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_DESTROY = 0x0002;
    private const uint WM_NULL = 0x0000;

    private const int IDM_OPEN = 1001;
    private const int IDM_EXIT = 1002;

    private readonly string _toolTip;
    private readonly string _iconPath;
    private readonly bool _isZh;
    private Thread? _thread;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public SystemTray(string iconPath, string toolTip, bool isZh)
    {
        _iconPath = iconPath;
        _toolTip = toolTip;
        _isZh = isZh;
        _thread = new Thread(MessageLoop) { IsBackground = true, Name = "OpenCodeNet.Tray" };
        if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void MessageLoop()
    {
        var wndProc = new WndProcDelegate(WndProc);
        var cls = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = GetModuleHandle(IntPtr.Zero),
            lpszClassName = "OpenCodeNetTrayWnd",
        };
        RegisterClassW(ref cls);

        // WS_EX_TOOLWINDOW (0x80) + WS_POPUP (0x80000000)：隐藏工具窗口，不出现在任务栏
        _hwnd = CreateWindowExW(0x80, cls.lpszClassName!, "OpenCodeNetTray", unchecked((uint)0x80000000),
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, cls.hInstance, IntPtr.Zero);

        if (_hIcon == IntPtr.Zero)
            _hIcon = LoadIconFromFile(_iconPath);

        if (_hwnd != IntPtr.Zero)
        {
            var data = CreateData();
            Shell_NotifyIconW(NIM_ADD, ref data);
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TRAYICON:
                switch (lParam.ToInt32())
                {
                    case WM_LBUTTONUP:
                        OpenRequested?.Invoke();
                        break;
                    case WM_RBUTTONUP:
                        ShowContextMenu(hwnd);
                        break;
                }
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
    }

    private NOTIFYICONDATAW CreateData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _toolTip,
    };

    private void ShowContextMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        AppendMenuW(menu, 0, IDM_OPEN, _isZh ? "打开界面" : "Open Window");
        AppendMenuW(menu, 0x0008, 0, IntPtr.Zero); // MF_SEPARATOR
        AppendMenuW(menu, 0, IDM_EXIT, _isZh ? "退出系统" : "Exit");

        GetCursorPos(out var pt);
        SetForegroundWindow(hwnd);
        var cmd = TrackPopupMenu(menu, 0x0100, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
        PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);

        if (cmd == IDM_OPEN) OpenRequested?.Invoke();
        else if (cmd == IDM_EXIT) ExitRequested?.Invoke();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IntPtr LoadIconFromFile(string path)
    {
        try
        {
            // 关键：GetHicon() 返回的 HICON 依赖 Bitmap 的 GDI+ 位图数据，
            // 不可在此方法内 Dispose Bitmap，否则托盘图标在 explorer 侧渲染为空白。
            var bitmap = new System.Drawing.Bitmap(path);
            return bitmap.GetHicon();
        }
        catch
        {
            return LoadIconW(IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            var data = CreateData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            PostMessageW(_hwnd, WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
        }
        if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string? lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
        uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern int DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(IntPtr lpModuleName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, IntPtr lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);
}
