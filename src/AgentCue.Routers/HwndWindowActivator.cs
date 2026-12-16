using System.Globalization;
using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

/// <summary>
/// 句柄路由。载荷键 <c>hwnd</c> 为十进制或 <c>0x</c> 十六进制。
/// 激活与 <see cref="AppWindowActivator"/> 一样走 <see cref="Win32Native.TryRestoreAndForeground"/>。
/// 句柄已销毁时按 <c>sourceId</c> 降级到工作区窗口或宿主主进程，而不是直接失败。
/// </summary>
public sealed class HwndWindowActivator : ITargetActivator
{
    private readonly Func<IntPtr, bool> _isWindow;
    private readonly Func<IntPtr, bool> _activate;
    private readonly Func<IReadOnlyList<DesktopWindow>> _enumerateWindows;

    public HwndWindowActivator()
        : this(null, null, null)
    {
    }

    public HwndWindowActivator(
        Func<IntPtr, bool>? isWindow,
        Func<IntPtr, bool>? activate,
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows)
    {
        _isWindow = isWindow ?? Win32Native.IsWindowAlive;
        _activate = activate ?? Win32Native.TryRestoreAndForeground;
        _enumerateWindows = enumerateWindows ?? EnumerateRealWindows;
    }

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, "hwnd", StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();

        // 句柄仍存活时只唤醒它。置前失败也不改走别的窗口，避免点错进程。
        if (payload.TryGetValue("hwnd", out var text)
            && TryParseHwnd(text, out var hwnd)
            && _isWindow(hwnd))
        {
            return Task.FromResult(_activate(hwnd));
        }

        var fallback = WorkspaceWindowActivator.SelectFallbackWindow(_enumerateWindows(), payload);
        if (fallback == IntPtr.Zero)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_activate(fallback));
    }

    /// <summary>句柄是否仍指向一个存在的窗口。</summary>
    public static bool IsLiveWindow(IntPtr hwnd)
    {
        return Win32Native.IsWindowAlive(hwnd);
    }

    /// <summary>
    /// 解析十进制或 <c>0x</c> 十六进制句柄。小于等于 0 的值一律拒绝。
    /// </summary>
    public static bool TryParseHwnd(string? text, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        long number;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number))
            {
                return false;
            }
        }
        else if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return false;
        }

        if (number <= 0)
        {
            return false;
        }

        hwnd = new IntPtr(number);
        return true;
    }

    /// <summary>读取宿主顶层窗口标题，供运行中卡片在缺少工程名时回填。</summary>
    public static string TryReadWindowTitle(IntPtr hwnd)
    {
        return Win32Native.TryReadWindowText(hwnd);
    }

    /// <summary>当前前台顶层窗口。一级激活成功后，没有载荷句柄时用它做二级穿透的起点。</summary>
    public static IntPtr TryGetForegroundWindow()
    {
        return Win32Native.TryGetForegroundWindow();
    }

    private static IReadOnlyList<DesktopWindow> EnumerateRealWindows()
    {
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName, window.ProcessId))
            .ToArray();
    }
}
