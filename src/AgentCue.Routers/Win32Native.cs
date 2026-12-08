using System.Runtime.InteropServices;
using System.Text;

namespace AgentCue.Routers;

internal static class Win32Native
{
    private const int SwRestore = 9;
    private const int GwOwner = 4;

    public static bool TryRestoreAndForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            return false;
        }

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }

        SetForegroundWindow(hwnd);
        return true;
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
