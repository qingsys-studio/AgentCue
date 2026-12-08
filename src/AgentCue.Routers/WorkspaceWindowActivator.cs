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
    /// 终端类进程黑名单：workspace 路由的语义是"点到承载该工程的编辑器窗口"，
    /// 终端窗口（PowerShell、Windows Terminal、conhost 等）只是运行外壳，
    /// 点它弹出来的是一个黑色命令行窗口——那正是用户抱怨的误跳。
    /// 因此这里一律排除，即便标题里恰好包含工程名也不考虑。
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
        ["codex"] = "Codex",
        ["claude"] = "Claude",
        ["windsurf"] = "Windsurf",
        ["trae"] = "Trae"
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
        var hwnd = SelectWindow(_enumerateWindows(), payload);
        if (hwnd == IntPtr.Zero)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_activate(hwnd));
    }

    public static IntPtr SelectWindow(IReadOnlyList<DesktopWindow> windows, IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.TryGetValue("workspacePath", out var path))
        {
            return IntPtr.Zero;
        }

        var folder = LeafName(path);
        if (folder.Length == 0)
        {
            return IntPtr.Zero;
        }

        var sourceId = Read(payload, "sourceId") ?? Read(payload, "SourceId");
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

            // 无条件排除终端类进程：workspace 路由永远不该落到黑窗上。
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

    /// <summary>
    /// 是否为终端类进程。这类进程即便标题含工程名也不能被 workspace 路由激活，
    /// 否则用户点卡片看到的是一个黑底命令行窗口。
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
