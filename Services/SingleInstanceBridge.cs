namespace CursorAccountSwitcher.Services;

/// <summary>
/// 单实例唤起桥：第二个进程启动时通过命名事件通知第一个进程把主窗口提到前台，
/// 不再弹「已经在运行」的提示框后尴尬退出。
/// </summary>
public sealed class SingleInstanceBridge : IDisposable
{
    private const string WakeEventName = @"Local\CursorAccountSwitcher.WakeWindow";

    private readonly EventWaitHandle _wakeEvent;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    private SingleInstanceBridge(EventWaitHandle wakeEvent, Action onWake)
    {
        _wakeEvent = wakeEvent;
        var thread = new Thread(() => ListenLoop(onWake))
        {
            IsBackground = true,
            Name = "SingleInstanceWakeListener",
        };
        thread.Start();
    }

    public static SingleInstanceBridge? StartListening(Action onWake)
    {
        try
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            return new SingleInstanceBridge(ev, onWake);
        }
        catch
        {
            return null;
        }
    }

    public static bool SignalExistingInstance()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(WakeEventName);
            return ev.Set();
        }
        catch
        {
            return false;
        }
    }

    private void ListenLoop(Action onWake)
    {
        var handles = new WaitHandle[] { _wakeEvent, _cts.Token.WaitHandle };
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    onWake();
                }
                else
                {
                    break;
                }
            }
            catch
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _wakeEvent.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
