using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CursorAccountSwitcher.Services;
using Microsoft.Web.WebView2.Core;

namespace CursorAccountSwitcher;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private UiBridge? _bridge;
    private DesktopIntegration? _desktop;
    private bool _minimizeToTray;
    private bool _trayHintShown;
    private bool _forceExit;

    public bool HotkeyActive => _desktop?.HotkeyActive ?? false;

    public MainWindow()
    {
        InitializeComponent();
        var prefs = AppPrefs.Load();
        _minimizeToTray = prefs.MinimizeToTray;
        ApplySurfaceBackground(prefs.Theme);
        RestoreWindowBounds(prefs);
        Loaded += OnLoaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var prefs = AppPrefs.Load();
        ApplyTheme(prefs.Theme);

        _desktop = new DesktopIntegration(
            this,
            onShow: ShowAndFocus,
            onToggle: ToggleVisibility,
            onExit: ExitApplication,
            getQuickAccounts: () => _bridge?.GetTrayQuickAccounts() ?? Array.Empty<DesktopIntegration.TrayAccountItem>(),
            onQuickAccount: id => _bridge?.QuickActivateFromTray(id));
        _desktop.SetHotkeyEnabled(prefs.GlobalHotkeyEnabled);

        if (App.StartMinimized && prefs.MinimizeToTray)
        {
            Hide();
        }
    }

    public void ApplyDesktopPrefs(bool minimizeToTray, bool globalHotkeyEnabled)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => ApplyDesktopPrefs(minimizeToTray, globalHotkeyEnabled));
            return;
        }

        _minimizeToTray = minimizeToTray;
        _desktop?.SetHotkeyEnabled(globalHotkeyEnabled);
    }

    public void ShowAndFocus()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ShowAndFocus);
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ToggleVisibility()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ToggleVisibility);
            return;
        }

        if (IsVisible && WindowState != WindowState.Minimized && IsActive)
        {
            if (_minimizeToTray)
            {
                Hide();
            }
            else
            {
                WindowState = WindowState.Minimized;
            }
        }
        else
        {
            ShowAndFocus();
        }
    }

    public void ExitApplication()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ExitApplication);
            return;
        }

        _forceExit = true;
        Close();
    }

    /// <summary>
    /// 同步窗口底色、WebView2 默认底色与 Win11 DWM 原生标题栏配色（深色 #0B0E14 / 亮色 #F1F5F9），
    /// 切换主题或首次启动时都无割裂、无闪屏，同时保留 Win11 原生圆角与贴靠布局。
    /// </summary>
    public void ApplyTheme(string? theme)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => ApplyTheme(theme));
            return;
        }

        var isLight = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        ApplySurfaceBackground(isLight ? "light" : "dark");

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            var dark = isLight ? 0 : 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref dark, sizeof(int));
            }

            // Win32 COLORREF 格式为 0x00BBGGRR
            var captionColor = isLight ? ToColorRef(0xF1, 0xF5, 0xF9) : ToColorRef(0x0B, 0x0E, 0x14);
            var textColor = isLight ? ToColorRef(0x47, 0x55, 0x69) : ToColorRef(0x94, 0xA3, 0xB8);
            var borderColor = isLight ? ToColorRef(0xCB, 0xD5, 0xE1) : ToColorRef(0x1E, 0x26, 0x36);

            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }
        catch
        {
            // 旧版系统不支持自定义标题栏颜色时静默回退。
        }
    }

    private void ApplySurfaceBackground(string? theme)
    {
        var isLight = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
        Background = isLight
            ? new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9))
            : new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x14));
        Browser.DefaultBackgroundColor = isLight
            ? System.Drawing.Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9)
            : System.Drawing.Color.FromArgb(0xFF, 0x0B, 0x0E, 0x14);
    }

    private void RestoreWindowBounds(AppPrefs prefs)
    {
        if (prefs.WindowWidth is >= 680 and <= 3840 && prefs.WindowHeight is >= 500 and <= 2160)
        {
            Width = prefs.WindowWidth.Value;
            Height = prefs.WindowHeight.Value;
        }

        if (prefs.WindowLeft is { } l && prefs.WindowTop is { } t)
        {
            var vl = SystemParameters.VirtualScreenLeft;
            var vt = SystemParameters.VirtualScreenTop;
            var vr = vl + SystemParameters.VirtualScreenWidth;
            var vb = vt + SystemParameters.VirtualScreenHeight;
            if (l >= vl - 100 && l < vr - 160 && t >= vt - 40 && t < vb - 120)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = l;
                Top = t;
            }
        }

        if (prefs.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void PersistWindowBounds()
    {
        if (_bridge is null) return;
        var rect = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (rect.Width >= 680 && rect.Height >= 500)
        {
            _bridge.UpdateWindowBounds(rect.Left, rect.Top, rect.Width, rect.Height, WindowState == WindowState.Maximized);
        }
    }

    private static int ToColorRef(byte r, byte g, byte b) => (b << 16) | (g << 8) | r;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        try
        {
            // 用户数据放在自己的目录，别和 Cursor 的混在一起。
            var userDataFolder = Path.Combine(AppPrefs.RootDir, "webview");
            Directory.CreateDirectory(userDataFolder);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await Browser.EnsureCoreWebView2Async(env);

            var core = Browser.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;

            // 只允许加载本地界面，禁止任何外部导航。
            core.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith("https://app.local/", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                }
            };
            core.NewWindowRequested += (_, args) => args.Handled = true;

            _bridge = new UiBridge(this, core);
            core.WebMessageReceived += _bridge.OnWebMessage;

            var uiRoot = Path.Combine(AppContext.BaseDirectory, "assets", "ui");
            core.SetVirtualHostNameToFolderMapping(
                "app.local", uiRoot, CoreWebView2HostResourceAccessKind.DenyCors);

            // 注入 native 桥
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.__native = function (json) { window.chrome.webview.postMessage(json); };");

            core.Navigate("https://app.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "界面初始化失败：\n\n" + ex.Message +
                "\n\n如果提示缺少 WebView2 运行时，请安装 Microsoft Edge WebView2 Runtime 后重试。",
                "多账号工作台", MessageBoxButton.OK, MessageBoxImage.Error);
            _forceExit = true;
            Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        PersistWindowBounds();

        if (_minimizeToTray && !_forceExit)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _desktop?.ShowBalloon("多账号工作台已转入托盘", "后台继续监听项目同步与离线用量；双击托盘图标恢复，右键可快捷切号或退出。");
            }

            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _desktop?.Dispose();
        _bridge?.SavePrefs();
        base.OnClosed(e);
    }
}
