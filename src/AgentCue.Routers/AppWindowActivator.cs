using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

/// <summary>
/// 通用客户端窗口激活器：按 <c>appHint</c> 进程名与 <c>titleHint</c> 标题打分，
/// 还原并置顶目标窗口。永不激活资源管理器与 AgentCue 自身。
/// </summary>
public sealed class AppWindowActivator : ITargetActivator
{
    public const string RouteTypeName = "app-window";

    /// <summary>宽松子串匹配的最小长度，避免 `app`、`exe` 等通用片段造成误命中。</summary>
    private const int MinSubstringMatchLength = 3;

    private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "agentcue",
        "agentcue.app"
    };

    private static readonly Dictionary<string, string> AppHintAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "chrome",
        ["msedge"] = "msedge",
        ["edge"] = "msedge",
        ["firefox"] = "firefox",
        ["brave"] = "brave",
        ["vivaldi"] = "vivaldi",
        ["opera"] = "opera",
        ["workbuddy"] = "WorkBuddy",
        ["deepseek"] = "DeepSeek",
        ["cursor"] = "Cursor",
        ["codex"] = "Codex",
        ["claude"] = "Claude",
        ["kimi"] = "Kimi",
        ["qwen"] = "Qwen",
        ["doubao"] = "Doubao",
        ["perplexity"] = "Perplexity",
        ["poe"] = "Poe",
        ["chatgpt"] = "ChatGPT",
        ["openai"] = "OpenAI",
        ["gemini"] = "Gemini",
        ["windowsterminal"] = "WindowsTerminal",
        ["pwsh"] = "pwsh",
        ["powershell"] = "powershell",
        ["cmd"] = "cmd"
    };

    public AppWindowActivator(
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows = null,
        Func<IntPtr, bool>? activate = null)
    {
        EnumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        ActivateWindow = activate ?? Win32Native.TryRestoreAndForeground;
    }

    internal Func<IReadOnlyList<DesktopWindow>> EnumerateWindows { get; }

    internal Func<IntPtr, bool> ActivateWindow { get; }

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, RouteTypeName, StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();
        var hwnd = SelectWindow(EnumerateWindows(), payload);
        if (hwnd == IntPtr.Zero)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(ActivateWindow(hwnd));
    }

    public static IntPtr SelectWindow(IReadOnlyList<DesktopWindow> windows, IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);
        var appHint = NormalizeAppHint(Read(payload, "appHint"));
        var titleHint = Read(payload, "titleHint")?.Trim();
        var appName = Read(payload, "appName") ?? Read(payload, "appId");
        var processTarget = appHint is null ? NormalizeProcessName(appName) : MapToProcessName(appHint);

        IntPtr best = IntPtr.Zero;
        var bestScore = 0;
        var matchedCount = 0;
        IntPtr soleCandidate = IntPtr.Zero;
        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero || IsExcluded(window.ProcessName))
            {
                continue;
            }

            string? processName = window.ProcessName;
            var processMatched = processTarget is null
                ? true
                : ProcessMatches(processName, processTarget);
            if (processTarget is not null && !processMatched)
            {
                continue;
            }

            if (window.ProcessName.Equals("agentcue.app", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = 0;
            if (processTarget is not null && processMatched)
            {
                score += 40;
                // 进程名精确命中优于 `WorkBuddy-app` 之类的变体命中，避免同族多进程时选错窗口。
                if (IsExactProcessMatch(processName, processTarget))
                {
                    score += 10;
                }
            }

            if (!string.IsNullOrWhiteSpace(titleHint))
            {
                var hintScore = ScoreTitle(window.Title, titleHint);
                if (hintScore == 0 && processTarget is not null)
                {
                    // 进程已命中但没有标题线索时仍然保留，作为单窗口兜底候选。
                    score += 0;
                }
                else
                {
                    score += hintScore;
                }
            }

            matchedCount++;
            if (matchedCount == 1)
            {
                soleCandidate = window.Hwnd;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = window.Hwnd;
            }
        }

        if (bestScore > 0)
        {
            return best;
        }

        if (processTarget is not null && matchedCount == 1)
        {
            return soleCandidate;
        }

        return IntPtr.Zero;
    }

    private static IReadOnlyList<DesktopWindow> EnumerateRealWindows()
    {
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName, window.ProcessId))
            .ToArray();
    }

    private static int ScoreTitle(string title, string hint)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        if (title.Contains(" - " + hint + " - ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith(hint + " - ", StringComparison.OrdinalIgnoreCase)
            || title.EndsWith(" - " + hint, StringComparison.OrdinalIgnoreCase))
        {
            return 30;
        }

        if (title.Contains(hint, StringComparison.OrdinalIgnoreCase))
        {
            return 20;
        }

        return 0;
    }

    private static bool IsExcluded(string? processName)
    {
        var normalized = StripExtension(processName);
        return normalized.Length == 0 || ExcludedProcesses.Contains(normalized);
    }

    private static bool IsExactProcessMatch(string? processName, string target)
    {
        return StripExtension(processName).Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProcessMatches(string? processName, string target)
    {
        var normalized = StripExtension(processName);
        if (normalized.Length == 0)
        {
            return false;
        }

        if (normalized.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 去除分隔符后比对，使 `workbuddy` 能命中 `WorkBuddy-app` / `WorkBuddy.App` 等变体。
        var squeezedProcess = Squeeze(normalized);
        var squeezedTarget = Squeeze(target);
        if (squeezedProcess.Length == 0 || squeezedTarget.Length == 0)
        {
            return false;
        }

        if (squeezedProcess.Equals(squeezedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 子串匹配要求较短一侧足够长，避免 `app`、`exe` 这类通用片段误命中。
        var shorter = Math.Min(squeezedProcess.Length, squeezedTarget.Length);
        if (shorter < MinSubstringMatchLength)
        {
            return false;
        }

        return squeezedProcess.Contains(squeezedTarget, StringComparison.OrdinalIgnoreCase)
            || squeezedTarget.Contains(squeezedProcess, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>去掉空白与常见分隔符（<c>-</c> <c>_</c> <c>.</c> <c>空格</c>），用于宽松比对。</summary>
    private static string Squeeze(string value)
    {
        var buffer = new char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (ch is '-' or '_' or '.' or ' ')
            {
                continue;
            }

            buffer[length++] = ch;
        }

        return new string(buffer, 0, length);
    }

    private static string? NormalizeAppHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return null;
        }

        return hint.Trim();
    }

    private static string MapToProcessName(string appHint)
    {
        var key = StripExtension(appHint);
        if (AppHintAliases.TryGetValue(key, out var mapped))
        {
            return mapped;
        }

        foreach (var pair in AppHintAliases)
        {
            if (key.Contains(pair.Key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return appHint.Trim();
    }

    private static string? NormalizeProcessName(string? value)
    {
        var normalized = StripExtension(value);
        return normalized.Length == 0 ? null : normalized;
    }

    private static string StripExtension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var name = Path.GetFileName(value.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name;
    }

    private static string? Read(IReadOnlyDictionary<string, string> payload, string key)
    {
        return payload.TryGetValue(key, out var value) ? value : null;
    }
}
