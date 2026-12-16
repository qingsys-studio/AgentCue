using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

/// <summary>
/// 一个可见顶层窗口。<paramref name="ProcessId"/> 用于终端多开时的精确区分，
/// 默认 <c>0</c> 表示"未知"，相关逻辑需容忍这种情况。
/// </summary>
public readonly record struct DesktopWindow(IntPtr Hwnd, string Title, string ProcessName, int ProcessId = 0);

public sealed class WorkspaceWindowActivator : ITargetActivator
{
    /// <summary>
    /// 终端类进程黑名单。只在严格 GUI 编辑器（Cursor、Antigravity 等）以及
    /// 其它非 CLI 的 workspace 路由上生效，避免编辑器任务误跳黑窗。
    /// <c>terminal</c> 路由，以及 claude / opencode / codex 这类 CLI 来源，不走这份黑名单。
    /// </summary>
    private static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell",
        "pwsh",
        "cmd",
        "conhost",
        "windowsterminal",
        "windowsterminalpreview",
        "wt",
        "bash",
        "wsl",
        "ubuntu",
        "mintty",
        "alacritty",
        "wezterm",
        "conemu",
        "tabby",
        "hyper",
        "terminus"
    };

    /// <summary>
    /// 已知编辑器来源到进程名的映射。
    /// <para>
    /// 这些来源的 workspace 事件必须<b>严格</b>落在对应编辑器进程内，
    /// 不允许回退到任何其它进程——否则就可能激活同名工程目录的终端窗口。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, string> EditorProcessBySource = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cursor"] = "Cursor",
        ["windsurf"] = "Windsurf",
        ["trae"] = "Trae",
        ["antigravity"] = "Antigravity"
    };

    /// <summary>CLI 来源：点击应落到终端宿主，而不是一个不存在的同名 GUI 进程。</summary>
    private static readonly HashSet<string> CliSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude",
        "opencode",
        "codex"
    };

    private readonly Func<IReadOnlyList<DesktopWindow>> _enumerateWindows;
    private readonly Func<IntPtr, bool> _activate;

    public WorkspaceWindowActivator(
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows = null,
        Func<IntPtr, bool>? activate = null)
    {
        _enumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        _activate = activate ?? Win32Native.TryRestoreAndForeground;
    }

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, "workspace", StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();
        var hwnd = SelectWindow(_enumerateWindows(), payload, Read(payload, "routeType") ?? Read(payload, "RouteType"));
        if (hwnd == IntPtr.Zero)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_activate(hwnd));
    }

    public static IntPtr SelectWindow(IReadOnlyList<DesktopWindow> windows, IReadOnlyDictionary<string, string> payload)
    {
        return SelectWindow(windows, payload, null);
    }

    /// <param name="routeType">
    /// 显式路由。为空时读取载荷里的 <c>routeType</c>，再没有则按 workspace 处理。
    /// </param>
    public static IntPtr SelectWindow(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload,
        string? routeType)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);

        var sourceId = Read(payload, "sourceId") ?? Read(payload, "SourceId");
        var route = FirstNonEmpty(routeType, Read(payload, "routeType"), Read(payload, "RouteType")) ?? "workspace";
        payload.TryGetValue("workspacePath", out var path);
        var folder = string.IsNullOrWhiteSpace(path) ? string.Empty : LeafName(path);

        // terminal 路由和 CLI 来源允许命中终端进程；目录名对不上时回退到枚举顺序中的第一个终端窗口
        // （顶层窗口枚举即 Z 序，第一个就是最近活跃的终端主窗口）。
        if (AllowsTerminalTarget(route, sourceId))
        {
            return SelectTerminalHost(windows, folder);
        }

        if (folder.Length == 0)
        {
            return IntPtr.Zero;
        }

        var requiredProcess = RequiredProcess(Read(payload, "windowHint"), sourceId);

        // 已知编辑器来源必须严格锁定在该编辑器的进程内。
        // 这种情况下即便目录名没命中，也只在该进程的窗口里回退，
        // 绝不跨进程去激活一个标题含工程名的终端黑窗。
        var strictEditor = requiredProcess is not null && IsEditorProcess(requiredProcess);

        var candidates = new List<DesktopWindow>();
        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero || IsExplorer(window.ProcessName))
            {
                continue;
            }

            // 严格 GUI 编辑器与非 CLI 的 workspace 路由排除终端，防止编辑器任务误跳黑窗。
            if (IsTerminal(window.ProcessName))
            {
                continue;
            }

            if (requiredProcess is not null
                && !window.ProcessName.Equals(requiredProcess, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidates.Add(window);
        }

        if (candidates.Count == 0)
        {
            return IntPtr.Zero;
        }

        DesktopWindow? best = null;
        var bestScore = 0;
        foreach (var window in candidates)
        {
            var score = ScoreTitle(window.Title, folder);
            if (score > bestScore)
            {
                bestScore = score;
                best = window;
            }
        }

        if (bestScore > 0 && best is not null)
        {
            return best.Value.Hwnd;
        }

        // 目录名没命中时的回退策略：
        //   - 严格编辑器来源（Cursor / Codex 等）：回退到该编辑器进程里的任意窗口，
        //     宁可点到同进程的另一个窗口，也绝不跨进程去碰终端。
        //   - 其它来源：仅当候选唯一时才回退，避免在多进程间瞎猜。
        if (strictEditor)
        {
            return candidates[0].Hwnd;
        }

        if (requiredProcess is not null && candidates.Count == 1)
        {
            return candidates[0].Hwnd;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// hwnd 路由降级：先按工作区目录在可见窗口里择优，选不中再按来源唤醒宿主主进程。
    /// Cursor 没有目录名时也会落到 Cursor 主窗口，而不是直接报失败。
    /// </summary>
    public static IntPtr SelectFallbackWindow(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload)
    {
        var selected = SelectWindow(windows, payload);
        if (selected != IntPtr.Zero)
        {
            return selected;
        }

        return SelectHostMainWindow(windows, Read(payload, "sourceId") ?? Read(payload, "SourceId"));
    }

    /// <summary>
    /// 按来源找宿主主窗口。已知编辑器锁定对应进程的第一个可见顶层窗口；
    /// CLI 来源回退到最近的终端窗口。没有来源时返回 <see cref="IntPtr.Zero"/>。
    /// </summary>
    public static IntPtr SelectHostMainWindow(IReadOnlyList<DesktopWindow> windows, string? sourceId)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return IntPtr.Zero;
        }

        var source = sourceId.Trim();
        if (EditorProcessBySource.TryGetValue(source, out var process))
        {
            foreach (var window in windows)
            {
                if (window.Hwnd == IntPtr.Zero || IsExplorer(window.ProcessName))
                {
                    continue;
                }

                if (window.ProcessName.Equals(process, StringComparison.OrdinalIgnoreCase))
                {
                    return window.Hwnd;
                }
            }

            return IntPtr.Zero;
        }

        if (CliSources.Contains(source))
        {
            return SelectTerminalHost(windows, string.Empty);
        }

        return IntPtr.Zero;
    }

    /// <summary>当前可见顶层窗口，顺序与系统 Z 序一致（越靠前越先返回）。</summary>
    public static IReadOnlyList<DesktopWindow> ListVisibleWindows()
    {
        return EnumerateRealWindows();
    }

    /// <summary>
    /// 按来源在可见窗口里找主窗口。工作区目录名命中优先；否则前台窗口；再否则 Z 序最顶层。
    /// </summary>
    public static DesktopWindow? SelectClientHost(
        IReadOnlyList<DesktopWindow> windows,
        string? sourceId,
        string? workspaceHint,
        IntPtr foreground)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return null;
        }

        var source = sourceId.Trim();
        var candidates = new List<DesktopWindow>();
        if (EditorProcessBySource.TryGetValue(source, out var process))
        {
            foreach (var window in windows)
            {
                if (window.Hwnd == IntPtr.Zero)
                {
                    continue;
                }

                var name = NormalizeProcessName(window.ProcessName);
                if (name is not null && name.Equals(process, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(window);
                }
            }
        }
        else if (CliSources.Contains(source))
        {
            foreach (var window in windows)
            {
                if (window.Hwnd == IntPtr.Zero || IsExplorer(window.ProcessName))
                {
                    continue;
                }

                if (IsTerminal(window.ProcessName))
                {
                    candidates.Add(window);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var leaf = string.IsNullOrWhiteSpace(workspaceHint) ? null : LeafName(workspaceHint);
        if (!string.IsNullOrWhiteSpace(leaf) && leaf.Length >= 3)
        {
            var titled = new List<DesktopWindow>();
            foreach (var window in candidates)
            {
                if (window.Title.Contains(leaf, StringComparison.OrdinalIgnoreCase))
                {
                    titled.Add(window);
                }
            }

            if (titled.Count > 0)
            {
                candidates = titled;
            }
        }

        if (foreground != IntPtr.Zero)
        {
            foreach (var window in candidates)
            {
                if (window.Hwnd == foreground)
                {
                    return window;
                }
            }
        }

        return candidates[0];
    }

    private static IReadOnlyList<DesktopWindow> EnumerateRealWindows()
    {
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName))
            .ToArray();
    }

    private static string? RequiredProcess(string? windowHint, string? sourceId)
    {
        // 已知编辑器来源优先：即便外部传了一个指向终端的 windowHint，
        // 也不能让 workspace 路由去激活终端黑窗。这是本次误跳的防线之一。
        if (!string.IsNullOrWhiteSpace(sourceId)
            && EditorProcessBySource.TryGetValue(sourceId.Trim(), out var editorProcess))
        {
            return editorProcess;
        }

        if (!string.IsNullOrWhiteSpace(windowHint))
        {
            var hint = windowHint.Trim();

            // 终端类 hint 在 workspace 路由下没有意义，直接忽略，
            // 交给后续按目录名在非终端窗口里择优。
            if (IsTerminal(hint))
            {
                return null;
            }

            return hint;
        }

        return null;
    }

    private static int ScoreTitle(string title, string folder)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        if (title.Contains(" - " + folder + " - ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith(folder + " - ", StringComparison.OrdinalIgnoreCase)
            || title.EndsWith(" - " + folder, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (title.Contains(folder, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static bool IsExplorer(string processName)
    {
        return processName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>终端进程判断，供终端路由在无标题命中时复用同一份黑名单的反面。</summary>
    internal static bool IsTerminalProcess(string? processName)
    {
        return IsTerminal(processName);
    }

    /// <summary>
    /// 是否为终端类进程。严格 GUI 的 workspace 路由下，这类进程即便标题含工程名也不能激活。
    /// </summary>
    private static bool IsTerminal(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        return TerminalProcesses.Contains(NormalizeProcessName(processName)!);
    }

    /// <summary>是否为已知编辑器进程（Cursor、Codex、Claude 等）。</summary>
    private static bool IsEditorProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = NormalizeProcessName(processName)!;
        foreach (var editor in EditorProcessBySource.Values)
        {
            if (string.Equals(normalized, editor, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>去掉 .exe 后缀并修剪空白，便于比较进程名。</summary>
    private static string? NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        var name = Path.GetFileName(processName.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// 在终端进程集合里按目录名打分；没有命中时返回列表中第一个终端窗口（最近活跃）。
    /// </summary>
    private static IntPtr SelectTerminalHost(IReadOnlyList<DesktopWindow> windows, string folder)
    {
        IntPtr recent = IntPtr.Zero;
        IntPtr best = IntPtr.Zero;
        var bestScore = 0;
        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero || IsExplorer(window.ProcessName) || !IsTerminal(window.ProcessName))
            {
                continue;
            }

            if (recent == IntPtr.Zero)
            {
                recent = window.Hwnd;
            }

            if (folder.Length == 0)
            {
                continue;
            }

            var score = ScoreTitle(window.Title, folder);
            if (score > bestScore)
            {
                bestScore = score;
                best = window.Hwnd;
            }
        }

        return bestScore > 0 ? best : recent;
    }

    private static bool AllowsTerminalTarget(string route, string? sourceId)
    {
        if (route.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return false;
        }

        return CliSources.Contains(sourceId.Trim());
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static string? Read(IReadOnlyDictionary<string, string> payload, string key)
    {
        return payload.TryGetValue(key, out var value) ? value : null;
    }

    private static string LeafName(string path)
    {
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return Path.GetFileName(trimmed);
    }
}
