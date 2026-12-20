using System.Globalization;
using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

/// <summary>
/// 终端宿主窗口激活器：解决"同时开多个终端窗口分别跑不同 CLI 时点卡片要落到正确窗口"的问题。
/// <para>
/// 三级策略：
/// <list type="number">
///   <item>精确句柄：<c>--emit</c> 现场抓到的 <c>terminalHwnd</c> 仍然有效且可见，直接激活。</item>
///   <item>多窗口打分：按 <c>terminalPid</c>（回退 <c>terminalProcess</c>）筛出该终端的所有可见窗口，
///         再用"工作区目录名"与"来源厂商标识"对标题打分，取最高分。</item>
///   <item>兜底：交给 <see cref="AppWindowActivator"/> 的通用匹配逻辑。</item>
/// </list>
/// 硬性排除 <c>explorer</c> 与 AgentCue 自身，永远不会把提醒点回自己身上。
/// </para>
/// </summary>
public sealed class TerminalWindowActivator : ITargetActivator
{
    public const string RouteTypeName = "terminal";

    /// <summary>标题包含工作区末级目录名的得分。</summary>
    public const int WorkspaceScore = 30;

    /// <summary>工作区名以精确词段出现的额外加分。</summary>
    public const int WorkspaceWordBoundaryBonus = 15;

    /// <summary>标题包含来源厂商标识（如 <c>opencode</c>）的得分。</summary>
    public const int SourceScore = 25;

    /// <summary>终端进程本身命中的基础分，确保"同终端但无标题线索"时也能选中它。</summary>
    public const int ProcessScore = 5;

    private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "agentcue",
        "agentcue.app"
    };

    private readonly Func<IReadOnlyList<DesktopWindow>> _enumerateWindows;
    private readonly Func<IntPtr, bool> _activate;
    private readonly Func<IntPtr, bool> _isVisible;
    private readonly Action<string> _log;

    public TerminalWindowActivator(
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows = null,
        Func<IntPtr, bool>? activate = null,
        Func<IntPtr, bool>? isVisible = null,
        Action<string>? log = null)
    {
        _enumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        _activate = activate ?? Win32Native.TryRestoreAndForeground;
        _isVisible = isVisible ?? Win32Native.IsWindowVisibleSafe;
        _log = log ?? NoOpLog;
    }

    private static readonly Action<string> NoOpLog = _ => { };

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, RouteTypeName, StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();

        var windows = SafeEnumerate();
        var sourceId = NormalizeSource(Read(payload, "sourceId") ?? Read(payload, "SourceId"));

        // 1) 精确句柄直达：只认它，绝不因为句柄失效就误切到别的终端窗口。
        if (TryParseHwnd(Read(payload, "terminalHwnd"), out var precise)
            && _isVisible(precise)
            && IsStillTargetable(windows, precise))
        {
            var ok = _activate(precise);
            LogRoute(windows, sourceId, "precise-hwnd", precise, ok);
            return Task.FromResult(ok);
        }

        // 2) 多窗口打分。
        var scored = SelectByScore(windows, payload);
        if (scored != IntPtr.Zero)
        {
            var ok = _activate(scored);
            LogRoute(windows, sourceId, "score", scored, ok);
            return Task.FromResult(ok);
        }

        // 2b) CLI 来源在句柄和标题都对不上时，回退到最近活跃的终端主窗口（枚举顺序即 Z 序）。
        if (IsCliSource(sourceId))
        {
            var recent = windows.FirstOrDefault(window =>
                window.Hwnd != IntPtr.Zero
                && !IsExcluded(window.ProcessName)
                && WorkspaceWindowActivator.IsTerminalProcess(window.ProcessName));
            if (recent.Hwnd != IntPtr.Zero)
            {
                var ok = _activate(recent.Hwnd);
                LogRoute(windows, sourceId, "recent-terminal", recent.Hwnd, ok);
                return Task.FromResult(ok);
            }
        }

        // 3) 兜底：通用 app-window 逻辑。
        var fallbackPayload = BuildFallbackPayload(payload);
        var hwnd = AppWindowActivator.SelectWindow(windows, fallbackPayload);
        var activated = hwnd != IntPtr.Zero && _activate(hwnd);
        LogRoute(windows, sourceId, hwnd != IntPtr.Zero ? "app-fallback" : "none", hwnd, activated);
        return Task.FromResult(activated);
    }

    private void LogRoute(
        IReadOnlyList<DesktopWindow> windows,
        string sourceId,
        string rule,
        IntPtr hwnd,
        bool activated)
    {
        try
        {
            var targetName = "-";
            if (hwnd != IntPtr.Zero)
            {
                foreach (var window in windows)
                {
                    if (window.Hwnd == hwnd)
                    {
                        targetName = window.ProcessName;
                        break;
                    }
                }
            }

            _log(
                "routeType=terminal"
                + " sourceId=" + (string.IsNullOrWhiteSpace(sourceId) ? "-" : sourceId)
                + " rule=" + rule
                + " hwnd=0x" + hwnd.ToInt64().ToString("X", CultureInfo.InvariantCulture)
                + " target=" + targetName
                + " activated=" + (activated ? "1" : "0"));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// 纯逻辑入口：在给定窗口集合中按终端线索打分选择，选不出返回 <see cref="IntPtr.Zero"/>。
    /// 不负责"精确句柄"那一步，便于单独验证打分规则。
    /// </summary>
    public static IntPtr SelectByScore(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);

        var terminalPid = ParsePid(Read(payload, "terminalPid"));
        var terminalProcess = NormalizeProcessName(Read(payload, "terminalProcess"));
        var workspaceLeaf = LeafName(Read(payload, "workspacePath"));
        var sourceId = NormalizeSource(Read(payload, "sourceId") ?? Read(payload, "SourceId"));
        var openEnded = terminalPid is null && terminalProcess.Length == 0;
        var cliSource = IsCliSource(sourceId);

        var candidates = windows
            .Where(window => window.Hwnd != IntPtr.Zero && !IsExcluded(window.ProcessName))
            .Where(window =>
                !openEnded && (terminalPid is not null && window.ProcessId == terminalPid
                    || terminalPid is null && ProcessNameMatches(window.ProcessName, terminalProcess))
                || openEnded && (!cliSource || WorkspaceWindowActivator.IsTerminalProcess(window.ProcessName)))
            .ToArray();

        // 只筛出 1 个候选窗口：直接命中，这是"独立 PowerShell / 单窗终端"的常见情形。
        if (candidates.Length == 1)
        {
            return candidates[0].Hwnd;
        }

        if (candidates.Length == 0)
        {
            return IntPtr.Zero;
        }

        IntPtr best = IntPtr.Zero;
        var bestScore = 0;
        foreach (var window in candidates)
        {
            var score = Score(window, workspaceLeaf, sourceId);
            if (score > bestScore)
            {
                bestScore = score;
                best = window.Hwnd;
            }
        }

        return bestScore > 0 ? best : IntPtr.Zero;
    }

    /// <summary>单个候选窗口的得分（纯函数，便于测试覆盖打分权重）。</summary>
    public static int Score(DesktopWindow window, string workspaceLeaf, string sourceId)
    {
        if (IsExcluded(window.ProcessName))
        {
            return 0;
        }

        var score = ProcessScore;
        var title = window.Title ?? string.Empty;

        if (workspaceLeaf.Length > 0 && title.Length > 0)
        {
            if (ContainsTitle(title, workspaceLeaf))
            {
                score += WorkspaceScore;
                if (ContainsAsWord(title, workspaceLeaf))
                {
                    score += WorkspaceWordBoundaryBonus;
                }
            }
        }

        if (sourceId.Length > 0 && title.Length > 0 && ContainsTitle(title, sourceId))
        {
            score += SourceScore;
        }

        return score;
    }

    private IReadOnlyList<DesktopWindow> SafeEnumerate()
    {
        try
        {
            return _enumerateWindows() ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static IReadOnlyList<DesktopWindow> EnumerateRealWindows()
    {
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName, window.ProcessId))
            .ToArray();
    }

    /// <summary>
    /// 精确句柄是否仍然"属于一个可聚焦的终端"。
    /// 窗口已销毁或属于 explorer / AgentCue 时判定失效，交给后续策略。
    /// </summary>
    private static bool IsStillTargetable(IReadOnlyList<DesktopWindow> windows, IntPtr hwnd)
    {
        var match = windows.FirstOrDefault(window => window.Hwnd == hwnd);
        if (match != default(DesktopWindow))
        {
            return !IsExcluded(match.ProcessName);
        }

        // 枚举器可能拿不到该窗口（权限/时序），此时以 Win32 可见性判定为准。
        return true;
    }

    /// <summary>兜底时把终端线索翻译成 <see cref="AppWindowActivator"/> 认识的键。</summary>
    private static Dictionary<string, string> BuildFallbackPayload(IReadOnlyDictionary<string, string> payload)
    {
        var fallback = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in payload)
        {
            fallback[pair.Key] = pair.Value;
        }

        if (!fallback.ContainsKey("appHint"))
        {
            var process = NormalizeProcessName(Read(payload, "terminalProcess"));
            if (process.Length > 0)
            {
                fallback["appHint"] = process;
            }
            else
            {
                var source = NormalizeSource(Read(payload, "sourceId") ?? Read(payload, "SourceId"));
                var hint = SourceToProcessHint(source);
                if (hint.Length > 0)
                {
                    fallback["appHint"] = hint;
                }
            }
        }

        return fallback;
    }

    private static bool IsCliSource(string sourceId)
    {
        return sourceId is "claude" or "opencode" or "codex";
    }

    /// <summary>CLI 厂商 → 它在 Windows 上最可能的窗口宿主进程名。</summary>
    private static string SourceToProcessHint(string sourceId)
    {
        return sourceId switch
        {
            "claude" => "WindowsTerminal",
            "codex" => "WindowsTerminal",
            "opencode" => "WindowsTerminal",
            "cursor" => "Cursor",
            _ => string.Empty
        };
    }

    private static bool IsExcluded(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return normalized.Length == 0 || ExcludedProcesses.Contains(normalized);
    }

    private static bool ProcessNameMatches(string? processName, string target)
    {
        if (target.Length == 0)
        {
            return false;
        }

        var normalized = NormalizeProcessName(processName);
        return normalized.Length > 0
            && normalized.Contains(target, StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var name = Path.GetFileName(processName.Trim());
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static string NormalizeSource(string? sourceId)
    {
        return string.IsNullOrWhiteSpace(sourceId) ? string.Empty : sourceId.Trim().ToLowerInvariant();
    }

    private static string LeafName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return Path.GetFileName(trimmed);
    }

    private static bool ContainsTitle(string title, string needle)
    {
        return title.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断 <paramref name="needle"/> 是否以"独立词段"出现在标题中：
    /// 前后不是字母或数字，避免 <c>ProjectB</c> 误命中 <c>ProjectBX</c>。
    /// </summary>
    internal static bool ContainsAsWord(string title, string needle)
    {
        if (title.Length == 0 || needle.Length == 0)
        {
            return false;
        }

        var index = 0;
        while (index <= title.Length - needle.Length)
        {
            var found = title.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var before = found == 0 ? '\0' : title[found - 1];
            var afterIndex = found + needle.Length;
            var after = afterIndex >= title.Length ? '\0' : title[afterIndex];
            if (!IsWordChar(before) && !IsWordChar(after))
            {
                return true;
            }

            index = found + 1;
        }

        return false;
    }

    private static bool IsWordChar(char value)
    {
        return char.IsLetterOrDigit(value) || value == '_';
    }

    private static int? ParsePid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid
            : null;
    }

    private static bool TryParseHwnd(string? text, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            hwnd = new IntPtr(hex);
            return true;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            hwnd = new IntPtr(number);
            return true;
        }

        return false;
    }

    private static string? Read(IReadOnlyDictionary<string, string> payload, string key)
    {
        return payload.TryGetValue(key, out var value) ? value : null;
    }
}
