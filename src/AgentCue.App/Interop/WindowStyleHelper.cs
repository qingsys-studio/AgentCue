using System.Runtime.InteropServices;

namespace AgentCue.App.Interop;

internal static class WindowStyleHelper
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExAppWindow = 0x00040000;
    private const long WsExLayered = 0x00080000;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    public static void ApplyToolWindowStyle(IntPtr hwnd)
    {
        Update(hwnd, style => (style | WsExToolWindow) & ~WsExAppWindow);
    }

    public static void SetClickThrough(IntPtr hwnd, bool enabled)
    {
        Update(hwnd, style => enabled
            ? style | WsExTransparent | WsExLayered
            : (style & ~WsExTransparent) | WsExLayered);
    }

    public static void SetNoActivate(IntPtr hwnd, bool enabled)
    {
        Update(hwnd, style => enabled ? style | WsExNoActivate : style & ~WsExNoActivate);
    }

    private static void Update(IntPtr hwnd, Func<long, long> change)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var current = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        var next = change(current);
        if (next == current)
        {
            return;
        }

        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(next));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, index)
            : new IntPtr(GetWindowLong32(hwnd, index));
    }

    private static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value)
    {
        return IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, index, value)
            : new IntPtr(SetWindowLong32(hwnd, index, value.ToInt32()));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
