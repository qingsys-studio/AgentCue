using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentCue.App.Services;

/// <summary>
/// 在 <c>--emit</c> 执行瞬间捕获"当前终端宿主"的信息，供主进程精准聚焦对应窗口。
/// <para>
/// 多开场景（同时开 3 个 Windows Terminal 分别跑 Claude / OpenCode / Codex）里，
/// 单纯按进程名找窗口必然选错，因此这里尽量抓到唯一的 <c>HWND</c>；
/// 抓不到时退化为 (PID, 进程名) 线索，由路由层再做窗口标题打分。
/// </para>
/// <para>
/// 全过程异常吞掉：<c>--emit</c> 是编辑器/终端调用的短命子命令，绝不允许因为探测失败而阻塞退出。
/// </para>
/// </summary>
public static class TerminalContextDetector
{
    /// <summary>向上回溯祖先进程的最大层数。</summary>
    public const int MaxAncestorDepth = 12;

    /// <summary>已知终端 / 编辑器宿主进程名（小写，不含扩展名）。</summary>
    public static readonly IReadOnlyList<string> KnownHostProcesses =
    [
        "windowsterminal",
        "pwsh",
        "powershell",
        "cmd",
        "wezterm-gui",
        "alacritty",
        "mintty",
        "code",
        "cursor"
    ];

    /// <summary>永不作为聚焦目标的进程。</summary>
    private static readonly HashSet<string> NeverTargetProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "agentcue",
        "agentcue.app",
        "svchost",
        "winlogon",
        "csrss",
        "smss",
        "services",
        "wininit",
        "lsass",
        "dwm",
        "runtimebroker",
        "shellexperiencehost",
        "startmenuexperiencehost",
        "searchhost",
        "textinputhost"
    };

    /// <summary>
    /// 探测当前进程的终端宿主上下文。
    /// </summary>
    /// <param name="enumerateWindows">
    /// 可见顶层窗口枚举器，默认走真实 Win32；测试可注入假数据。
    /// </param>
    /// <param name="currentDirectory">当前目录，默认 <see cref="Environment.CurrentDirectory"/>。</param>
    /// <param name="selfProcessId">自身 PID，默认当前进程；测试可注入。</param>
    public static TerminalContext Detect(
        Func<IReadOnlyList<TerminalWindowInfo>>? enumerateWindows = null,
        string? currentDirectory = null,
        int? selfProcessId = null)
    {
        var windows = SafeEnumerateWindows(enumerateWindows);
        var workspace = SafeCurrentDirectory(currentDirectory);

        // 1) 传统控制台：GetConsoleWindow 拿到的就是那个 ConHost 窗口，最精确。
        var consoleHwnd = SafeGetConsoleWindow();
        if (consoleHwnd != IntPtr.Zero && IsWindowVisibleSafe(consoleHwnd))
        {
            var consoleWindow = windows.FirstOrDefault(candidate => candidate.Hwnd == consoleHwnd);
            var hasMatch = consoleWindow != default(TerminalWindowInfo);
            return new TerminalContext(
                ConsoleHwnd: consoleHwnd,
                TerminalHwnd: consoleHwnd,
                TerminalPid: hasMatch ? consoleWindow.ProcessId : null,
                TerminalProcess: hasMatch ? consoleWindow.ProcessName : null,
                WorkspacePath: workspace,
                AncestorChain: []);
        }

        // 2) 沿父进程链回溯，找终端宿主。
        var chain = SafeBuildAncestorChain(selfProcessId ?? Environment.ProcessId);
        return MatchAncestors(chain, windows, workspace);
    }

    /// <summary>
    /// 纯逻辑：根据祖先进程链与可见窗口列表，选出最可信的终端窗口。
    /// </summary>
    internal static TerminalContext MatchAncestors(
        IReadOnlyList<ProcessNode> ancestors,
        IReadOnlyList<TerminalWindowInfo> windows,
        string? workspace)
    {
        IntPtr? preciseHwnd = null;
        int? terminalPid = null;
        string? terminalProcess = null;

        foreach (var node in ancestors)
        {
            // 即便上游把 explorer / AgentCue 标记成了宿主，这里也要拒绝，
            // 否则记录下来的 PID 只会把路由引回桌面或自己。
            if (!node.IsKnownHost || IsNeverTarget(node.Name))
            {
                continue;
            }

            // 优先取"该进程恰好只持有一个可见顶层窗口"的情况，这就是最可靠的直达句柄。
            var owned = windows
                .Where(window => window.ProcessId == node.ProcessId && !window.Excluded)
                .ToArray();

            if (owned.Length == 1)
            {
                preciseHwnd = owned[0].Hwnd;
                terminalPid = node.ProcessId;
                terminalProcess = node.Name;
                break;
            }

            // 多窗口（如 3 个 WindowsTerminal 窗口共享同一 PID）时无法在此确定，
            // 只记录进程线索，交给路由层按标题打分。
            if (terminalPid is null)
            {
                terminalPid = node.ProcessId;
                terminalProcess = node.Name;
            }
        }

        if (terminalPid is null && terminalProcess is null && preciseHwnd is null)
        {
            return new TerminalContext(IntPtr.Zero, IntPtr.Zero, null, null, workspace, ancestors);
        }

        return new TerminalContext(
            ConsoleHwnd: IntPtr.Zero,
            TerminalHwnd: preciseHwnd ?? IntPtr.Zero,
            TerminalPid: terminalPid,
            TerminalProcess: terminalProcess,
            WorkspacePath: workspace,
            AncestorChain: ancestors);
    }

    /// <summary>
    /// 向上回溯父进程链（含自身），最多 <see cref="MaxAncestorDepth"/> 层。
    /// 每一层都标记是否为已知终端宿主，并带上该进程名（供路由层按名前缀匹配）。
    /// </summary>
    internal static IReadOnlyList<ProcessNode> BuildAncestorChain(
        int startProcessId,
        Func<uint, ParentProcessInfo?>? lookups = null)
    {
        var lookup = lookups ?? LookupParentProcess;
        var chain = new List<ProcessNode>();
        var visited = new HashSet<uint>();
        var current = unchecked((uint)startProcessId);

        for (var depth = 0; depth < MaxAncestorDepth && current != 0; depth++)
        {
            if (!visited.Add(current))
            {
                break;
            }

            ParentProcessInfo? info;
            try
            {
                info = lookup(current);
            }
            catch (Exception)
            {
                break;
            }

            if (info is null)
            {
                break;
            }

            var name = NormalizeProcessName(info.Value.Name);
            chain.Add(new ProcessNode(unchecked((int)current), name, IsKnownHost(name)));
            current = info.Value.ParentProcessId;
        }

        return chain;
    }

    internal static bool IsKnownHost(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var name = NormalizeProcessName(processName);
        if (NeverTargetProcesses.Contains(name))
        {
            return false;
        }

        return KnownHostProcesses.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsNeverTarget(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length == 0 || NeverTargetProcesses.Contains(normalized);
    }

    /// <summary>探测结果。所有字段都可能为空，表示"没探测到"。</summary>
    public sealed record TerminalContext(
        IntPtr ConsoleHwnd,
        IntPtr TerminalHwnd,
        int? TerminalPid,
        string? TerminalProcess,
        string? WorkspacePath,
        IReadOnlyList<ProcessNode> AncestorChain)
    {
        public bool HasPreciseWindow => TerminalHwnd != IntPtr.Zero;

        public bool HasProcessHint => TerminalPid is not null || !string.IsNullOrWhiteSpace(TerminalProcess);
    }

    /// <summary>祖先进程节点。</summary>
    public readonly record struct ProcessNode(int ProcessId, string Name, bool IsKnownHost);

    internal readonly record struct ParentProcessInfo(uint ParentProcessId, string Name);
    /// <summary>枚举到的可见顶层窗口（与 <c>DesktopWindow</c> 解耦，便于测试注入）。</summary>
    public readonly record struct TerminalWindowInfo(IntPtr Hwnd, string Title, int ProcessId, string ProcessName)
    {
        public bool Excluded => IsNeverTarget(ProcessName);
    }

    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var name = processName.Trim();
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static IReadOnlyList<TerminalWindowInfo> SafeEnumerateWindows(
        Func<IReadOnlyList<TerminalWindowInfo>>? enumerateWindows)
    {
        try
        {
            if (enumerateWindows is not null)
            {
                return enumerateWindows() ?? [];
            }

            return EnumerateRealWindows();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>回溯祖先进程链；任何异常都收敛为空链。</summary>
    private static IReadOnlyList<ProcessNode> SafeBuildAncestorChain(int startProcessId)
    {
        try
        {
            return BuildAncestorChain(startProcessId);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string? SafeCurrentDirectory(string? currentDirectory)
    {
        try
        {
            var value = string.IsNullOrWhiteSpace(currentDirectory)
                ? Environment.CurrentDirectory
                : currentDirectory;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IntPtr SafeGetConsoleWindow()
    {
        try
        {
            return GetConsoleWindow();
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    private static bool IsWindowVisibleSafe(IntPtr hwnd)
    {
        try
        {
            return hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IReadOnlyList<TerminalWindowInfo> EnumerateRealWindows()
    {
        var results = new List<TerminalWindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != IntPtr.Zero)
                {
                    return true;
                }

                var title = ReadWindowTitle(hwnd);
                if (string.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == 0)
                {
                    return true;
                }

                results.Add(new TerminalWindowInfo(
                    hwnd,
                    title,
                    unchecked((int)pid),
                    ReadProcessNameByPid(pid)));
            }
            catch (Exception)
            {
                // 单个窗口读取失败不影响整体枚举。
            }

            return true;
        }, IntPtr.Zero);

        return results;
    }

    private static string ReadWindowTitle(IntPtr hwnd)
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

    private static string ReadProcessNameByPid(uint pid)
    {
        try
        {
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

    /// <summary>
    /// 读取某进程的父 PID 与进程名。优先使用 Toolhelp 快照一次性读取，
    /// 快照失败时退回 .NET 的 <see cref="Process"/> 查询。
    /// </summary>
    internal static ParentProcessInfo? LookupParentProcess(uint processId)
    {
        if (processId == 0)
        {
            return null;
        }

        try
        {
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot != IntPtr.Zero && snapshot != InvalidHandleValue)
            {
                try
                {
                    var entry = new ProcessEntry32 { DwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
                    if (Process32First(snapshot, ref entry))
                    {
                        do
                        {
                            if (entry.Th32ProcessID == processId)
                            {
                                return new ParentProcessInfo(entry.Th32ParentProcessID, entry.SzExeFile ?? string.Empty);
                            }
                        }
                        while (Process32Next(snapshot, ref entry));
                    }
                }
                finally
                {
                    CloseHandle(snapshot);
                }
            }
        }
        catch (Exception)
        {
            // 落到下面的 .NET 兜底。
        }

        try
        {
            using var process = Process.GetProcessById(unchecked((int)processId));
            return new ParentProcessInfo(0, process.ProcessName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int GwOwner = 4;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint DwSize;
        public uint CntUsage;
        public uint Th32ProcessID;
        public IntPtr Th32DefaultHeapID;
        public uint Th32ModuleID;
        public uint CntThreads;
        public uint Th32ParentProcessID;
        public int PcPriClassBase;
        public uint DwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzExeFile;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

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
}
