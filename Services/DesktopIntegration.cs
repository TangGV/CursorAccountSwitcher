using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// 零 WinForms 依赖的系统托盘图标、动态托盘菜单与全局热键（Ctrl+Alt+Space）。
/// 直接挂载在 MainWindow 的 HWND 消息循环上，避免引入 System.Windows.Forms 命名冲突。
/// </summary>
public sealed class DesktopIntegration : IDisposable
{
    private const int WmApp = 0x8000;
    private const int WmTrayIcon = WmApp + 1;
    private const int WmHotkey = 0x0312;
    private const int WmNull = 0x0000;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const int HotkeyId = 0x4341; // "CA"
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkSpace = 0x20;

    private const uint CmdShow = 1001;
    private const uint CmdExit = 1002;
    private const uint CmdAccountBase = 2000;

    public sealed record TrayAccountItem(string Id, string Label);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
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
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly Action _onShow;
    private readonly Action _onToggle;
    private readonly Action _onExit;
    private readonly Func<IReadOnlyList<TrayAccountItem>> _getQuickAccounts;
    private readonly Action<string> _onQuickAccount;

    private IntPtr _iconHandle;
    private bool _trayAdded;
    private bool _hotkeyRegistered;
    private bool _disposed;

    public bool HotkeyActive => _hotkeyRegistered;

    public DesktopIntegration(
        Window window,
        Action onShow,
        Action onToggle,
        Action onExit,
        Func<IReadOnlyList<TrayAccountItem>> getQuickAccounts,
        Action<string> onQuickAccount)
    {
        _hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _onShow = onShow;
        _onToggle = onToggle;
        _onExit = onExit;
        _getQuickAccounts = getQuickAccounts;
        _onQuickAccount = onQuickAccount;

        _source?.AddHook(WndProc);
        AddTrayIcon();
    }

    public void SetHotkeyEnabled(bool enable)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        if (enable && !_hotkeyRegistered)
        {
            _hotkeyRegistered = RegisterHotKey(_hwnd, HotkeyId, ModControl | ModAlt | ModNoRepeat, VkSpace);
        }
        else if (!enable && _hotkeyRegistered)
        {
            UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed || !_trayAdded || _hwnd == IntPtr.Zero) return;

        var data = NewData();
        data.uFlags = NifInfo;
        data.szInfoTitle = title;
        data.szInfo = text;
        data.dwInfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref data);
    }

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;

        _iconHandle = LoadAppSmallIcon();
        var data = NewData();
        data.uFlags = NifMessage | NifTip | (_iconHandle != IntPtr.Zero ? NifIcon : 0u);
        data.uCallbackMessage = WmTrayIcon;
        data.hIcon = _iconHandle;
        data.szTip = "多账号工作台（点击显示 / 右键快捷切号）";
        _trayAdded = Shell_NotifyIconW(NimAdd, ref data);
    }

    private NotifyIconData NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    private static IntPtr LoadAppSmallIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return IntPtr.Zero;
            var small = new IntPtr[1];
            var count = ExtractIconExW(exe, 0, null, small, 1);
            return count > 0 ? small[0] : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            _onToggle();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmTrayIcon)
        {
            var ev = lParam.ToInt64() & 0xFFFF;
            if (ev is WmLButtonUp or WmLButtonDblClk)
            {
                _onShow();
                handled = true;
            }
            else if (ev == WmRButtonUp)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(menu, MfString, (UIntPtr)CmdShow, "显示主窗口");
            SetMenuDefaultItem(menu, CmdShow, 0);

            var quick = _getQuickAccounts();
            if (quick.Count > 0)
            {
                AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
                var max = Math.Min(quick.Count, 12);
                for (var i = 0; i < max; i++)
                {
                    AppendMenuW(menu, MfString, (UIntPtr)(CmdAccountBase + (uint)i), quick[i].Label);
                }
            }

            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)CmdExit, "退出程序");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            if (cmd == CmdShow)
            {
                _onShow();
            }
            else if (cmd == CmdExit)
            {
                _onExit();
            }
            else if (cmd >= CmdAccountBase && cmd < CmdAccountBase + (uint)quick.Count)
            {
                _onQuickAccount(quick[(int)(cmd - CmdAccountBase)].Id);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SetHotkeyEnabled(false);

        if (_trayAdded && _hwnd != IntPtr.Zero)
        {
            var data = NewData();
            Shell_NotifyIconW(NimDelete, ref data);
            _trayAdded = false;
        }

        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }

        _source?.RemoveHook(WndProc);
    }
}
