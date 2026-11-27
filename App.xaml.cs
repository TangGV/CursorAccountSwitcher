using System.Windows;
using CursorAccountSwitcher.Services;

namespace CursorAccountSwitcher;

public partial class App : Application
{
    // 用 Local\ 而不是 Global\：多用户 / 远程会话各开一份互不影响，
    // Global\ 会让同一台机器上第二个用户完全打不开。
    private const string MutexName = @"Local\CursorAccountSwitcher.SingleInstance";

    private Mutex? _mutex;
    private SingleInstanceBridge? _wakeBridge;

    public static bool StartMinimized { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            if (!SingleInstanceBridge.SignalExistingInstance())
            {
                MessageBox.Show("多账号工作台已经在运行了。", "多账号工作台",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }

            Shutdown();
            return;
        }

        _wakeBridge = SingleInstanceBridge.StartListening(() =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (Current?.MainWindow is MainWindow mw)
                {
                    mw.ShowAndFocus();
                }
            });
        });

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "出错了", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeBridge?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
