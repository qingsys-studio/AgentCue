using System.Runtime.InteropServices;
using System.Text;

namespace AgentCue.Routers;

internal static class Win32Native
{
    private const int SwRestore = 9;
    private const int GwOwner = 4;

    /// <summary>
    /// 把目标窗口还原并拉到前台。
    /// 灵动岛点击时自身往往不是前台线程（无激活样式），直接 <c>SetForegroundWindow</c> 会被系统拒绝。
    /// 因此在两个线程不同的时候，先把当前线程分别挂到前台线程和目标线程上，再置顶、置前，最后拆开。
    /// </summary>
    public static bool TryRestoreAndForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        var wasIconic = IsIconic(hwnd);
        if (wasIconic)
        {
            ShowWindow(hwnd, SwRestore);
        }

        var foreground = GetForegroundWindow();
        var foregroundThread = foreground == IntPtr.Zero
            ? 0u
            : GetWindowThreadProcessId(foreground, out _);
        var targetThread = GetWindowThreadProcessId(hwnd, out _);
        var currentThread = GetCurrentThreadId();
        var attachedForeground = false;
        var attachedTarget = false;
        var foregrounded = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            }

            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
            {
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            }

            BringWindowToTop(hwnd);
            foregrounded = SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }

            if (attachedForeground)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        // 前台锁可能让 SetForegroundWindow 返回 false，但窗口其实已经在前台或已从最小化还原。
        if (foregrounded || GetForegroundWindow() == hwnd)
        {
            return true;
        }

        return wasIconic && IsWindow(hwnd) && !IsIconic(hwnd);
    }

    /// <summary>当前前台窗口。失败时返回 <see cref="IntPtr.Zero"/>。</summary>
    public static IntPtr TryGetForegroundWindow()
    {
        try
        {
            return GetForegroundWindow();
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>句柄是否仍指向一个存在的窗口。已销毁的 Electron 子窗口在这里为 false。</summary>
    public static bool IsWindowAlive(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return IsWindow(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 窗口当前是否处于最小化状态。用于"从最小化恢复后需要等待 UIA 树重建"的判定。
    /// 任何异常都按"未最小化"处理，不影响正常激活流程。
    /// </summary>
    public static bool IsMinimizedSafe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return IsWindow(hwnd) && IsIconic(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>供路由层判断"精确句柄是否仍然可见"，避免激活已销毁的窗口。</summary>
    public static bool IsWindowVisibleSafe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return IsWindow(hwnd) && IsWindowVisible(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static IReadOnlyList<(IntPtr Hwnd, string Title, string ProcessName, int ProcessId)> GetVisibleTopLevelWindows()
    {
        var list = new List<(IntPtr, string, string, int)>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            var title = ReadTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var processId);
            list.Add((hwnd, title, ReadProcessName(hwnd), unchecked((int)processId)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>读取顶层窗口标题。句柄无效或调用失败时返回空字符串。</summary>
    public static string TryReadWindowText(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            return ReadTitle(hwnd);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string ReadTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new StringBuilder(length + 1);
        _ = GetWindowText(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static string ReadProcessName(IntPtr hwnd)
    {
        try
        {
            if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid == 0)
            {
                return string.Empty;
            }

            var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return string.Empty;
            }

            try
            {
                var buffer = new StringBuilder(1024);
                var size = buffer.Capacity;
                if (!QueryFullProcessImageName(handle, 0, buffer, ref size) || size <= 0)
                {
                    return string.Empty;
                }

                return Path.GetFileNameWithoutExtension(buffer.ToString());
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, int uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    private const uint ProcessQueryLimitedInformation = 0x1000;
}
