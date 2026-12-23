using System;
using System.Collections.Generic;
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
    private const uint NIM_SETVERSION = 0x0004;
    private const uint NOTIFYICON_VERSION_4 = 4;
    private const uint NIF_MESSAGE = 0x0001;
    private const uint NIF_ICON = 0x0002;
    private const uint NIF_TIP = 0x0004;

    private const int WM_TRAYICON = 0x0400 + 1024; // WM_USER + 1024
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_DESTROY = 0x0002;
    private const int WM_HOTKEY = 0x0312;
    private const uint WM_NULL = 0x0000;
    private const int HOTKEY_ID = 9001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_ALT = 0x0001;
    private const uint VK_O = 0x4F;

    private const int IDM_OPEN = 1001;
    private const int IDM_EXIT = 1002;
    private const int IDM_NEW_SESSION = 1003;
    private const int IDM_MORE = 1004;
    private const int IDM_RECENT_BASE = 2000;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private static readonly uint WM_TASKBARCREATED = RegisterWindowMessageW("TaskbarCreated");

    private readonly string _toolTip;
    private readonly string _iconPath;
    private readonly bool _isZh;
    private Thread? _thread;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _hIcon = IntPtr.Zero;
    private bool _disposed;

    /// <summary>托盘右键菜单数据（对齐 WorkBuddy：最近任务分组 + 新对话/打开/退出）。</summary>
    public sealed record MenuData(
        IReadOnlyList<(string Id, string Title)> RecentSessions,
        string RecentHeader,
        string MoreLabel,
        string NewSessionLabel,
        string OpenLabel,
        string ExitLabel);

    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action? NewSessionRequested;
    public event Action<string>? ResumeSessionRequested;
    public Func<MenuData>? MenuDataProvider { get; set; }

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
            AddIcon();
            // 兜底全局热键 Ctrl+Alt+O：即使托盘图标被系统隐藏也能唤起界面
            try { RegisterHotKey(_hwnd, HOTKEY_ID, MOD_CONTROL | MOD_ALT, VK_O); }
            catch { /* 热键被占用时忽略，托盘仍可用 */ }
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void AddIcon()
    {
        var data = CreateData();
        Shell_NotifyIconW(NIM_ADD, ref data);
        var ver = CreateData();
        ver.uFlags = 0;
        ver.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, ref ver);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (WM_TASKBARCREATED != 0 && msg == (int)WM_TASKBARCREATED)
        {
            // Explorer 重启后重建托盘
            AddIcon();
            return IntPtr.Zero;
        }
        switch (msg)
        {
            case WM_HOTKEY:
                if (wParam.ToInt32() == HOTKEY_ID) OpenRequested?.Invoke();
                return IntPtr.Zero;
            case WM_TRAYICON:
                // NOTIFYICON_VERSION_4 下 lParam 为打包值：HIWORD=版本标记，LOWORD=真实 WM_* 消息
                switch (lParam.ToInt32() & 0xFFFF)
                {
                    case WM_LBUTTONUP:
                        OpenRequested?.Invoke();
                        break;
                    case WM_RBUTTONUP:
                    case 0x007B: // WM_CONTEXTMENU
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

        var data = MenuDataProvider?.Invoke() ?? new MenuData(
            [], _isZh ? "最近任务" : "Recent", _isZh ? "更多" : "More",
            _isZh ? "新对话" : "New Session", _isZh ? "打开 OpenCodeNet" : "Open OpenCodeNet",
            _isZh ? "退出 OpenCodeNet" : "Exit OpenCodeNet");

        // 「最近任务」分组标题（灰字、不可点）
        AppendMenuW(menu, 0x0001 | 0x0002, 0, data.RecentHeader); // MF_DISABLED | MF_GRAYED
        const int maxRecent = 3;
        var count = Math.Min(maxRecent, data.RecentSessions.Count);
        for (var i = 0; i < count; i++)
        {
            var s = data.RecentSessions[i];
            var title = Truncate(s.Title, 36) + (_isZh ? " · 任务" : " · Task");
            AppendMenuW(menu, 0, (uint)(IDM_RECENT_BASE + i), title);
        }
        if (data.RecentSessions.Count > maxRecent)
            AppendMenuW(menu, 0, IDM_MORE, data.MoreLabel + "  ›");
        AppendMenuW(menu, 0x0008, 0, IntPtr.Zero); // MF_SEPARATOR

        AppendMenuW(menu, 0, IDM_NEW_SESSION, data.NewSessionLabel);
        AppendMenuW(menu, 0, IDM_OPEN, data.OpenLabel);
        AppendMenuW(menu, 0x0008, 0, IntPtr.Zero);
        AppendMenuW(menu, 0, IDM_EXIT, data.ExitLabel);

        GetCursorPos(out var pt);
        SetForegroundWindow(hwnd);
        var cmd = TrackPopupMenu(menu, 0x0100, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
        PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);

        if (cmd == IDM_OPEN) OpenRequested?.Invoke();
        else if (cmd == IDM_EXIT) ExitRequested?.Invoke();
        else if (cmd == IDM_NEW_SESSION) NewSessionRequested?.Invoke();
        else if (cmd >= IDM_RECENT_BASE && cmd < IDM_RECENT_BASE + count)
        {
            var idx = (int)(cmd - IDM_RECENT_BASE);
            ResumeSessionRequested?.Invoke(data.RecentSessions[idx].Id);
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IntPtr LoadIconFromFile(string path)
    {
        // 标准 ICO + LoadImageW(IMAGE_ICON, LR_LOADFROMFILE)，Windows 11 托盘兼容性最好
        var h = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
        if (h != IntPtr.Zero) return h;
        h = LoadImageW(IntPtr.Zero, path, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
        if (h != IntPtr.Zero) return h;
        try
        {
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
            UnregisterHotKey(_hwnd, HOTKEY_ID);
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
