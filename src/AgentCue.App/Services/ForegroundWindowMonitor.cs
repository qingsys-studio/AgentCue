using System.Runtime.InteropServices;

namespace AgentCue.App.Services;

public sealed class ForegroundDwellEventArgs : EventArgs
{
    public ForegroundDwellEventArgs(IntPtr hwnd)
    {
        Hwnd = hwnd;
    }

    public IntPtr Hwnd { get; }
}

/// <summary>前台窗口在同一 HWND 上停留满防抖时间后通知。</summary>
public interface IForegroundWindowMonitor : IDisposable
{
    event EventHandler<ForegroundDwellEventArgs>? ForegroundDwelled;

    /// <summary>测试或钩子回调都走这里。每次调用都会重置停留计时。</summary>
    void NotifyForeground(IntPtr hwnd);
}

/// <summary>
/// 监听 <c>EVENT_SYSTEM_FOREGROUND</c>。用户在同一窗口连续停留 1800ms 才回调。
/// 钩子使用 <c>WINEVENT_OUTOFCONTEXT</c>，退出时 <c>UnhookWinEvent</c>。
/// </summary>
public sealed class ForegroundWindowMonitor : IForegroundWindowMonitor
{
    public static readonly TimeSpan DefaultDwell = TimeSpan.FromMilliseconds(1800);

    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;

    private readonly TimeSpan _dwell;
    private readonly WinEventDelegate _callback;
    private readonly Timer _timer;
    private readonly object _sync = new();
    private IntPtr _hook;
    private IntPtr _pending;
    private bool _disposed;

    public ForegroundWindowMonitor(TimeSpan? dwell = null, bool installHook = false)
    {
        var value = dwell ?? DefaultDwell;
        _dwell = value > TimeSpan.Zero ? value : DefaultDwell;
        _callback = OnWinEvent;
        _timer = new Timer(OnDwell, null, Timeout.Infinite, Timeout.Infinite);
        if (installHook)
        {
            Start();
        }
    }

    public event EventHandler<ForegroundDwellEventArgs>? ForegroundDwelled;

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _hook != IntPtr.Zero)
            {
                return;
            }

            _hook = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                IntPtr.Zero,
                _callback,
                0,
                0,
                WinEventOutOfContext);
        }
    }

    public void NotifyForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _pending = hwnd;
            _timer.Change(_dwell, Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        IntPtr hook;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            hook = _hook;
            _hook = IntPtr.Zero;
            _pending = IntPtr.Zero;
        }

        try
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }

        if (hook != IntPtr.Zero)
        {
            UnhookWinEvent(hook);
        }

        _timer.Dispose();
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime)
    {
        if (eventType != EventSystemForeground)
        {
            return;
        }

        NotifyForeground(hwnd);
    }

    private void OnDwell(object? state)
    {
        IntPtr hwnd;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            hwnd = _pending;
        }

        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        ForegroundDwelled?.Invoke(this, new ForegroundDwellEventArgs(hwnd));
    }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr module,
        WinEventDelegate callback,
        uint processId,
        uint threadId,
        uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
