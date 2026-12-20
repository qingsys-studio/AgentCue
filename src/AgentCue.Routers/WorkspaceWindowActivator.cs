using System.Globalization;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Diagnostics;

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
    private readonly Action<string> _log;
    private readonly IBrowserTabSwitcher? _tabSwitcher;
    private readonly TimeSpan _tabSwitchTimeout;
    private readonly Func<string, int, int?, bool>? _dispatchBrowserFocus;

    public WorkspaceWindowActivator(
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows = null,
        Func<IntPtr, bool>? activate = null,
        Action<string>? log = null,
        IBrowserTabSwitcher? tabSwitcher = null,
        TimeSpan? tabSwitchTimeout = null,
        Func<string, int, int?, bool>? dispatchBrowserFocus = null)
    {
        _enumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        _activate = activate ?? Win32Native.TryRestoreAndForeground;
        // 未显式注入时默认静默：这样单元测试构造该激活器不会写真实 LocalAppData。
        // 生产环境由 App 侧注入 DiagnosticLog.Write 以启用 [router] 诊断。
        _log = log ?? NoOpLog;
        _tabSwitcher = tabSwitcher;
        _tabSwitchTimeout = tabSwitchTimeout is { } custom && custom > TimeSpan.Zero
            ? custom
            : AppWindowActivator.DefaultTabSwitchTimeout;
        _dispatchBrowserFocus = dispatchBrowserFocus;
    }

    private static readonly Action<string> NoOpLog = _ => { };

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, "workspace", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();

        var windows = _enumerateWindows();
        var payloadRoute = Read(payload, "routeType") ?? Read(payload, "RouteType");
        var isBrowserBranch = IsBrowserWorkspacePayload(payload, payloadRoute);

        // 第 0 级（扩展原生精确切标签）：若载荷携带 clientId + tabId，立刻通过本地长轮询
        // 通知对应浏览器扩展调用 chrome.tabs.update(tabId, { active: true })。
        var extFocused = false;
        if (isBrowserBranch && TryDispatchExtensionFocus(payload))
        {
            extFocused = true;
        }

        var hwnd = SelectWindow(windows, payload, payloadRoute);
        var rule = LastHitRule;
        var tabSwitched = extFocused;

        // 扩展已切标签但首次枚举时窗口标题尚未刷新：短等 50ms 后重新枚举一次，
        // 此时目标浏览器窗口标题已变为该标签页标题，Win32 即可精准置顶突破前台锁。
        if (extFocused && IsFallbackBrowserRule(rule))
        {
            try
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                var refreshed = _enumerateWindows();
                var reselected = SelectWindow(refreshed, payload, payloadRoute);
                if (reselected != IntPtr.Zero && !IsFallbackBrowserRule(LastHitRule))
                {
                    windows = refreshed;
                    hwnd = reselected;
                    rule = "ext-tab+" + LastHitRule;
                }
            }
            catch (OperationCanceledException)
            {
                // 取消时不阻断已触发的扩展聚焦。
            }
        }

        // 第 2 级（后台标签页 UIA 兜底）：仅在扩展未在线或仍未命中标题时扫描 UIA 标签栏。
        if (isBrowserBranch
            && !extFocused
            && _tabSwitcher is not null
            && IsFallbackBrowserRule(rule))
        {
            var uiaMatch = await TryLocateBrowserTabWindowAsync(windows, payload, ct).ConfigureAwait(false);
            if (uiaMatch != IntPtr.Zero)
            {
                hwnd = uiaMatch;
                rule = "uia-tab-match";
                tabSwitched = true;
            }
        }

        if (hwnd == IntPtr.Zero)
        {
            LogRoute(windows, payload, payloadRoute, isBrowserBranch, extFocused ? "ext-tab-only" : rule, IntPtr.Zero, activated: extFocused, tabSwitched, extFocused);
            return extFocused;
        }

        var activated = _activate(hwnd) || extFocused;
        LogRoute(windows, payload, payloadRoute, isBrowserBranch, rule, hwnd, activated, tabSwitched, extFocused);
        return activated;
    }

    private bool TryDispatchExtensionFocus(IReadOnlyDictionary<string, string> payload)
    {
        if (_dispatchBrowserFocus is null)
        {
            return false;
        }

        var clientId = Read(payload, "clientId");
        var tabIdText = Read(payload, "tabId");
        if (string.IsNullOrWhiteSpace(clientId)
            || string.IsNullOrWhiteSpace(tabIdText)
            || !int.TryParse(tabIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tabId)
            || tabId < 0)
        {
            return false;
        }

        int? windowId = null;
        var windowIdText = Read(payload, "windowId");
        if (!string.IsNullOrWhiteSpace(windowIdText)
            && int.TryParse(windowIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWindowId)
            && parsedWindowId >= 0)
        {
            windowId = parsedWindowId;
        }

        try
        {
            return _dispatchBrowserFocus(clientId.Trim(), tabId, windowId);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsFallbackBrowserRule(string rule)
    {
        return rule is "none" or "fallback-apphint" or "fallback-first-browser";
    }

    private static bool IsBrowserWorkspacePayload(IReadOnlyDictionary<string, string> payload, string? routeType)
    {
        var sourceId = Read(payload, "sourceId") ?? Read(payload, "SourceId");
        var route = FirstNonEmpty(routeType, Read(payload, "routeType"), Read(payload, "RouteType")) ?? "workspace";
        if (AllowsTerminalTarget(route, sourceId))
        {
            return false;
        }

        payload.TryGetValue("workspacePath", out var path);
        if (!string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return IsChromiumBrowserSource(Read(payload, "appHint"))
            || IsChromiumBrowserSource(sourceId);
    }

    private async Task<IntPtr> TryLocateBrowserTabWindowAsync(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload,
        CancellationToken ct)
    {
        if (_tabSwitcher is null)
        {
            return IntPtr.Zero;
        }

        var hint = BrowserTabHint.FromPayload(payload);
        if (hint.IsEmpty
            || (string.IsNullOrWhiteSpace(hint.TabTitle)
                && string.IsNullOrWhiteSpace(BrowserTabMatcher.DomainKeyword(hint.TabDomain))))
        {
            return IntPtr.Zero;
        }

        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero
                || !IsBrowserProcess(window.ProcessName)
                || IsDevToolsWindow(window.Title))
            {
                continue;
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_tabSwitchTimeout);
                var switched = await _tabSwitcher
                    .TrySwitchTabAsync(window.Hwnd, hint, _tabSwitchTimeout, timeoutCts.Token)
                    .WaitAsync(_tabSwitchTimeout + TimeSpan.FromMilliseconds(100), ct)
                    .ConfigureAwait(false);
                if (switched)
                {
                    return window.Hwnd;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 单个窗口扫描超时，继续尝试下一个浏览器窗口。
            }
            catch (Exception)
            {
                // UIA 异常静默跳过，继续尝试下一个浏览器窗口。
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>独立打开的 DevTools 调试窗进程名与主浏览器相同，不应作为页面主窗口被选中。</summary>
    private static bool IsDevToolsWindow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return trimmed.Equals("DevTools", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DevTools -", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DevTools ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 最近一次 <see cref="SelectWindow"/> 的命中规则（<c>title-exact</c> / <c>env-hint</c> /
    /// <c>fallback-apphint</c> / <c>none</c>）。仅用于诊断日志，不参与路由决策。
    /// </summary>
    internal static string LastHitRule { get; private set; } = "none";

    /// <summary>
    /// 输出一行 <c>[router]</c> 诊断：让任何"点错窗口"都能直接从日志定位。
    /// <para>
    /// 包含：routeType、appHint、tabTitle（前 30 字）、实际分支、浏览器候选清单
    /// （pid:ProcessName:标题前 25 字）、命中规则、最终 hwnd + 进程名、激活结果。
    /// 绝不打印对话正文或令牌。
    /// </para>
    /// </summary>
    private void LogRoute(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload,
        string? routeType,
        bool isBrowserBranch,
        string rule,
        IntPtr hwnd,
        bool activated,
        bool tabSwitched,
        bool extFocused)
    {
        try
        {
            var appHint = Read(payload, "appHint") ?? "-";
            var tabTitle = FirstNonEmpty(Read(payload, "tabTitle"), Read(payload, "windowHint"));
            var browserCandidates = new List<string>();
            if (isBrowserBranch)
            {
                foreach (var window in windows)
                {
                    if (IsBrowserProcess(window.ProcessName))
                    {
                        browserCandidates.Add(
                            window.ProcessId + ":" + window.ProcessName + ":" + Truncate(window.Title, 25));
                    }
                }
            }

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
                "routeType=" + (routeType ?? "workspace")
                + " appHint=" + appHint
                + " tabTitle=" + Truncate(tabTitle, 30)
                + " branch=" + (isBrowserBranch ? "browser-pool" : "editor/terminal")
                + " candidates=[" + string.Join("; ", browserCandidates) + "]"
                + " rule=" + rule
                + " hwnd=0x" + hwnd.ToInt64().ToString("X", CultureInfo.InvariantCulture)
                + " target=" + targetName
                + " extFocus=" + (extFocused ? "1" : "0")
                + " tabSwitched=" + (tabSwitched ? "1" : "0")
                + " activated=" + (activated ? "1" : "0"));
        }
        catch (Exception)
        {
            // 诊断日志绝不能影响路由本身。
        }
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        var text = value.Trim().Replace(' ', '_');
        return text.Length <= max ? text : text[..max] + "…";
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

        LastHitRule = "none";
        var sourceId = Read(payload, "sourceId") ?? Read(payload, "SourceId");
        var route = FirstNonEmpty(routeType, Read(payload, "routeType"), Read(payload, "RouteType")) ?? "workspace";
        payload.TryGetValue("workspacePath", out var path);
        var folder = string.IsNullOrWhiteSpace(path) ? string.Empty : LeafName(path);

        // terminal 路由和 CLI 来源允许命中终端进程；目录名对不上时回退到枚举顺序中的第一个终端窗口
        // （顶层窗口枚举即 Z 序，第一个就是最近活跃的终端主窗口）。
        if (AllowsTerminalTarget(route, sourceId))
        {
            var termHwnd = SelectTerminalHost(windows, folder);
            LastHitRule = termHwnd != IntPtr.Zero ? "terminal-host" : "none";
            return termHwnd;
        }

        if (folder.Length == 0)
        {
            // 浏览器扩展事件通常没有 workspacePath，只有标签页标题（windowHint / titleHint）。
            // 这类事件按标题在浏览器窗口里择优置顶，而不是直接放弃。
            var browserHwnd = SelectBrowserWindowByHint(windows, payload);
            return browserHwnd;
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
            LastHitRule = "workspace-title";
            return best.Value.Hwnd;
        }

        // 目录名没命中时的回退策略：
        //   - 严格编辑器来源（Cursor / Codex 等）：回退到该编辑器进程里的任意窗口，
        //     宁可点到同进程的另一个窗口，也绝不跨进程去碰终端。
        //   - 其它来源：仅当候选唯一时才回退，避免在多进程间瞎猜。
        if (strictEditor)
        {
            LastHitRule = "editor-fallback";
            return candidates[0].Hwnd;
        }

        if (requiredProcess is not null && candidates.Count == 1)
        {
            LastHitRule = "process-sole";
            return candidates[0].Hwnd;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 按标签页标题（<c>windowHint</c> / <c>titleHint</c>）在<b>所有</b> Chromium 浏览器窗口里择优置顶。
    /// <para>
    /// 为什么候选池必须跨进程：比特浏览器（BitBrowser）会伪装成 Chrome UA 上报
    /// <c>appHint="chrome"</c>。若只在 <c>chrome</c> 进程里找，Gemini 标签页永远匹配不到，
    /// 最终误切到普通 Chrome 窗口——这是实测踩到的真实缺陷。
    /// </para>
    /// <para>
    /// 激活优先级：
    /// <list type="number">
    ///   <item>在整个浏览器候选池中，按 <c>windowHint</c> / <c>titleHint</c> 精确包含匹配
    ///     窗口标题（自动忽略 <c>- Google Chrome</c> / <c>- 比特浏览器</c> 等后缀差异）；</item>
    ///   <item>命中多个时，再用环境备注 / <c>appHint</c> 细分；</item>
    ///   <item>全部未命中，才按 <c>appHint</c> 降级到对应浏览器主窗口。</item>
    /// </list>
    /// </para>
    /// </summary>
    public static IntPtr SelectBrowserWindowByHint(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);

        var hint = FirstNonEmpty(
            Read(payload, "windowHint"),
            Read(payload, "titleHint"),
            Read(payload, "tabTitle"));
        var appHint = Read(payload, "appHint");
        LastHitRule = "none";

        // 只在该来源确实是浏览器时才做浏览器路由。
        var sourceIsBrowser = IsChromiumBrowserSource(appHint)
            || IsChromiumBrowserSource(Read(payload, "sourceId"))
            || IsChromiumBrowserSource(Read(payload, "SourceId"));
        if (!sourceIsBrowser)
        {
            return IntPtr.Zero;
        }

        // 候选池：所有主流 Chromium 浏览器进程（精确进程名匹配，见 IsBrowserProcess）。
        // 这里刻意不用 appHint 过滤，否则比特浏览器伪装成 chrome 时会被排除。
        // 同时过滤独立打开的 DevTools 调试窗口，避免把点击焦点切到 DevTools。
        var candidates = new List<DesktopWindow>();
        foreach (var window in windows)
        {
            if (window.Hwnd != IntPtr.Zero
                && IsBrowserProcess(window.ProcessName)
                && !IsDevToolsWindow(window.Title))
            {
                candidates.Add(window);
            }
        }

        if (candidates.Count == 0)
        {
            return IntPtr.Zero;
        }

        // ① 标题精确包含匹配（忽略浏览器后缀）。
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var keyword = NormalizeBrowserTitle(hint.Trim());
            var matched = new List<DesktopWindow>();
            var bestScore = 0;
            foreach (var window in candidates)
            {
                var score = ScoreTitleAgainst(NormalizeBrowserTitle(window.Title), keyword);
                if (score > bestScore)
                {
                    bestScore = score;
                    matched.Clear();
                    matched.Add(window);
                }
                else if (score > 0 && score == bestScore)
                {
                    matched.Add(window);
                }
            }

            // 多个命中时先用环境备注细分，再退回单命中。
            // 备注可能指向同进程的另一个环境（如两个 BitBrowser 窗口），
            // 因此必须在 matched 集合里按备注二次过滤，而不是只对单命中生效。
            if (matched.Count > 0)
            {
                var envLabel = Read(payload, "envLabel") ?? Read(payload, "environmentLabel");
                if (matched.Count > 1 && !string.IsNullOrWhiteSpace(envLabel))
                {
                    foreach (var window in matched)
                    {
                        if (window.Title.Contains(envLabel.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            LastHitRule = "env-hint";
                            return window.Hwnd;
                        }
                    }
                }

                if (matched.Count == 1)
                {
                    LastHitRule = "title-exact";
                    return matched[0].Hwnd;
                }

                // ② 仍多个：用 appHint 对应的进程名细分。
                if (!string.IsNullOrWhiteSpace(appHint))
                {
                    var targetProcess = appHint.Trim();
                    foreach (var window in matched)
                    {
                        if (ProcessNameEquals(window.ProcessName, targetProcess))
                        {
                            LastHitRule = "apphint-tiebreak";
                            return window.Hwnd;
                        }
                    }
                }

                // 无法细分时取 Z 序最靠前（枚举顺序第一个）的那个。
                LastHitRule = "title-multi-first";
                return matched[0].Hwnd;
            }
        }

        // ③ 标题未命中时，若有环境备注先按环境备注匹配（如比特浏览器多环境标题）。
        var fallbackEnvLabel = Read(payload, "envLabel") ?? Read(payload, "environmentLabel");
        if (!string.IsNullOrWhiteSpace(fallbackEnvLabel))
        {
            foreach (var window in candidates)
            {
                if (window.Title.Contains(fallbackEnvLabel.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    LastHitRule = "env-hint";
                    return window.Hwnd;
                }
            }
        }

        // ④ 所有浏览器窗口都没命中标题：按 appHint 降级到对应浏览器主窗口。
        if (!string.IsNullOrWhiteSpace(appHint))
        {
            var targetProcess = appHint.Trim();
            foreach (var window in candidates)
            {
                if (ProcessNameEquals(window.ProcessName, targetProcess))
                {
                    LastHitRule = "fallback-apphint";
                    return window.Hwnd;
                }
            }
        }

        // appHint 也没对上时，退回候选池第一个（最近活跃的浏览器主窗口）。
        LastHitRule = "fallback-first-browser";
        return candidates[0].Hwnd;
    }

    /// <summary>
    /// 主流 Chromium 浏览器进程名白名单（精确匹配，绝不模糊包含）。
    /// <para>
    /// 为什么禁止 <c>Contains("bit")</c>：那会命中 <c>Bitwarden</c>，
    /// 把任务跳到密码管理器窗口。因此这里只做等值比较（含少量已知变体后缀）。
    /// </para>
    /// </summary>
    internal static bool IsBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var name = NormalizeProcessName(processName);
        if (name is null)
        {
            return false;
        }

        // 精确等值匹配。允许带连字符/点号的变体（如 bit-browser），
        // 但绝不接受 "bitwarden" 这类只是前缀相同的进程。
        return name.ToLowerInvariant() switch
        {
            "chrome" or "google chrome" => true,
            "msedge" or "microsoft edge" => true,
            "chromium" => true,
            "bitbrowser" or "bit-browser" => true,
            "brave" or "brave browser" => true,
            "vivaldi" => true,
            "opera" or "opera gx" => true,
            "yandex" or "yandexbrowser" => true,
            "arc" => true,
            _ => false
        };
    }

    /// <summary>进程名是否等于给定浏览器标识（支持 appHint 别名，如 edge→msedge）。</summary>
    private static bool ProcessNameEquals(string? processName, string target)
    {
        var name = NormalizeProcessName(processName);
        if (name is null)
        {
            return false;
        }

        var normalizedTarget = NormalizeProcessName(target);
        if (normalizedTarget is null)
        {
            return false;
        }

        if (name.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 常见别名：edge → msedge。
        if (normalizedTarget.Equals("edge", StringComparison.OrdinalIgnoreCase)
            && name.Equals("msedge", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// 去掉窗口标题末尾的浏览器标识，让「标签页标题」与「窗口标题」可比。
    /// 例如 <c>X - Google Gemini - 比特浏览器</c> → <c>X - Google Gemini</c>。
    /// </summary>
    private static string NormalizeBrowserTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var text = title.Trim();
        string[] suffixes =
        [
            " - Google Chrome",
            " - Microsoft Edge",
            " - 比特浏览器",
            " - Chromium",
            " - Brave",
            " - Vivaldi",
            " - Opera",
            " - Yandex"
        ];

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && text.Length > suffix.Length)
                {
                    text = text[..^suffix.Length].TrimEnd();
                    changed = true;
                    break;
                }
            }
        }

        return text;
    }

    /// <summary>
    /// 窗口标题与标签页关键词的匹配打分。
    /// 完整包含关键词给 2 分（精确命中），仅前缀/后缀部分重合给 1 分。
    /// </summary>
    private static int ScoreTitleAgainst(string? windowTitle, string keyword)
    {
        if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(keyword))
        {
            return 0;
        }

        if (windowTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        // 关键词过长时（例如完整标题被截断），退化为前半段匹配。
        if (keyword.Length > 12)
        {
            var head = keyword[..12];
            if (windowTitle.Contains(head, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        return 0;
    }

    /// <summary>来源标识是否指向 Chromium 系浏览器（含比特浏览器）。</summary>
    private static bool IsChromiumBrowserSource(string? value)
    {
        return BrowserTabMatcher.IsChromiumAppHint(value);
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
        // 必须保留 ProcessId：诊断日志要按 pid:ProcessName:标题 的形式输出候选窗口清单，
        // 丢掉 pid 会让"同一进程开了多个环境"的场景无法定位。
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName, window.ProcessId))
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
