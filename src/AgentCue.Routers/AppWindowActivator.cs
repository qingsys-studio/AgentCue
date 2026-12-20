using System.Diagnostics;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Diagnostics;

namespace AgentCue.Routers;

/// <summary>
/// 通用客户端窗口激活器：按 <c>appHint</c> 进程名与 <c>titleHint</c> 标题打分，
/// 还原并置顶目标窗口。永不激活资源管理器与 AgentCue 自身。
/// <para>
/// 在此之上叠加两层"免插件精确跳转"：
/// <list type="number">
///   <item>载荷带有通过白名单校验的 <c>launchUri</c>（目前仅 <c>workbuddy://</c>）时，
///         优先走协议直达；失败再回退窗口置顶。</item>
///   <item>目标是 Chrome / Edge 且窗口已置顶成功时，追加一次受硬超时保护的
///         标签页切换尝试；该步骤失败绝不影响"窗口已置顶"这个结果。</item>
/// </list>
/// </para>
/// </summary>
public sealed class AppWindowActivator : ITargetActivator
{
    public const string RouteTypeName = "app-window";

    /// <summary>
    /// 允许通过 <c>UseShellExecute</c> 直接唤起的协议白名单。
    /// <para>
    /// 这里是唯一的安全闸门：通知载荷来自外部应用，若不做白名单校验，
    /// 一条构造过的 Toast 就能让 AgentCue 执行任意协议（含 <c>file://</c>）或本地文件。
    /// 新增协议必须走代码评审，不能在配置里放开。
    /// </para>
    /// </summary>
    private static readonly string[] AllowedLaunchSchemePrefixes = ["workbuddy://"];

    /// <summary>launchUri 的最大可接受长度，与解析层保持一致。</summary>
    public const int MaxLaunchUriLength = 2048;

    /// <summary>标签页切换的硬超时预算：超过就不再等待，直接保持浏览器置顶。</summary>
    public static readonly TimeSpan DefaultTabSwitchTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// 浏览器从最小化恢复后，Chromium 重建 UIA 标签树需要一点时间。
    /// 恢复后先让出 80ms 再尝试切换，否则首次枚举大概率拿到空树
    /// （运行期日志中反复出现的 <c>tab-switch no-tabitem</c> 即由此产生）。
    /// </summary>
    public static readonly TimeSpan DefaultRestoreSettleDelay = TimeSpan.FromMilliseconds(80);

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
        ["chromium"] = "chromium",
        // 比特浏览器：官方客户端进程名 BitBrowser；部分环境用自定义内核（Chromium 变体）。
        ["bitbrowser"] = "BitBrowser",
        ["bit-browser"] = "BitBrowser",
        ["bit"] = "BitBrowser",
        ["firefox"] = "firefox",
        ["brave"] = "brave",
        ["vivaldi"] = "vivaldi",
        ["opera"] = "opera",
        ["workbuddy"] = "WorkBuddy",
        ["antigravity"] = "Antigravity",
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
        Func<IntPtr, bool>? activate = null,
        Func<string, bool>? launchUri = null,
        IBrowserTabSwitcher? tabSwitcher = null,
        Action<string>? log = null,
        TimeSpan? tabSwitchTimeout = null,
        Func<IntPtr, bool>? isMinimized = null,
        TimeSpan? restoreSettleDelay = null)
    {
        EnumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        // HWND 与进程名两条激活路径共用同一套前台唤醒：
        // IsWindow 校验 → 最小化则 SW_RESTORE → 当前线程临时 AttachThreadInput
        // 到前台线程与目标线程 → BringWindowToTop + SetForegroundWindow → 分离。
        ActivateWindow = activate ?? Win32Native.TryRestoreAndForeground;
        LaunchUri = launchUri ?? LaunchUriWithShell;
        TabSwitcher = tabSwitcher;
        Log = log ?? (message => DiagnosticLog.Write("route", message));
        TabSwitchTimeout = tabSwitchTimeout is { } custom && custom > TimeSpan.Zero
            ? custom
            : DefaultTabSwitchTimeout;
        IsMinimized = isMinimized ?? Win32Native.IsMinimizedSafe;
        RestoreSettleDelay = restoreSettleDelay is { } settle && settle >= TimeSpan.Zero
            ? settle
            : DefaultRestoreSettleDelay;
    }

    internal Func<IReadOnlyList<DesktopWindow>> EnumerateWindows { get; }

    internal Func<IntPtr, bool> ActivateWindow { get; }

    /// <summary>判断窗口是否处于最小化；测试可注入以隔离真实 Win32 调用。</summary>
    internal Func<IntPtr, bool> IsMinimized { get; }

    /// <summary>从最小化恢复后等待 UIA 树重建的时长。</summary>
    internal TimeSpan RestoreSettleDelay { get; }

    /// <summary>协议启动委托。默认走 <c>UseShellExecute</c>；测试注入假实现以隔离真实进程。</summary>
    internal Func<string, bool> LaunchUri { get; }

    /// <summary>标签页切换器；为 <c>null</c> 时完全跳过（默认行为，保持既有语义）。</summary>
    internal IBrowserTabSwitcher? TabSwitcher { get; }

    internal Action<string> Log { get; }

    internal TimeSpan TabSwitchTimeout { get; }

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, RouteTypeName, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();

        // 1) 协议直达优先：只有白名单内的协议才允许进入这次调用。
        if (TryReadLaunchUri(payload, out var launchUri, out var rejection))
        {
            if (TryLaunchProtocol(launchUri))
            {
                Log("protocol-launch ok uri=" + launchUri);
                return true;
            }

            // 唤起失败（协议未注册、被策略拦截等）：无声回退到窗口置顶。
            Log("protocol-launch failed, fallback to window uri=" + launchUri);
        }
        else if (rejection is not null)
        {
            Log("protocol-launch rejected uri=" + rejection);
        }

        // 2) 原有窗口还原 + 置顶。
        var windows = EnumerateWindows();
        var target = SelectBestWindow(windows, payload);
        if (target.Hwnd == IntPtr.Zero)
        {
            Log(
                "routeType=app-window appHint=" + (Read(payload, "appHint") ?? "-")
                + " hwnd=0x0 target=- activated=0");
            return false;
        }

        // 必须在 ActivateWindow 之前判定：它内部会 SW_RESTORE，之后就不再是"最小化"了。
        var wasMinimized = IsMinimized(target.Hwnd);

        if (!ActivateWindow(target.Hwnd))
        {
            Log(
                "routeType=app-window appHint=" + (Read(payload, "appHint") ?? "-")
                + " hwnd=0x" + target.Hwnd.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture)
                + " target=" + target.ProcessName
                + " activated=0");
            return false;
        }

        Log(
            "routeType=app-window appHint=" + (Read(payload, "appHint") ?? "-")
            + " hwnd=0x" + target.Hwnd.ToInt64().ToString("X", System.Globalization.CultureInfo.InvariantCulture)
            + " target=" + target.ProcessName
            + " activated=1");

        // 3) 浏览器标签页渐进切换：窗口已置顶，这里失败也不能让整体变成失败。
        //    从最小化恢复时 Chromium 的 UIA 标签树需要重建时间，先让出 80ms 再尝试，
        //    否则首次枚举常拿到空树（运行期反复出现的 no-tabitem 即由此产生）。
        if (wasMinimized && TabSwitcher is not null)
        {
            try
            {
                await Task.Delay(RestoreSettleDelay, ct).ConfigureAwait(false);
                Log("tab-switch settle-after-restore ms=" 
                    + ((int)RestoreSettleDelay.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }

        await TrySwitchBrowserTabAsync(target, payload, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 从载荷里取协议链接并做白名单校验。
    /// 返回 <c>true</c> 表示可以尝试直达；<paramref name="rejection"/> 非空表示存在
    /// 但不合法的值（仅用于诊断日志，同样会回退到窗口置顶）。
    /// </summary>
    private static bool TryReadLaunchUri(
        IReadOnlyDictionary<string, string> payload,
        out string launchUri,
        out string? rejection)
    {
        launchUri = string.Empty;
        rejection = null;
        if (!payload.TryGetValue("launchUri", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (IsAllowedLaunchUri(raw))
        {
            launchUri = raw.Trim();
            return true;
        }

        rejection = raw.Trim();
        return false;
    }

    /// <summary>
    /// 协议白名单校验（纯逻辑）。
    /// <para>
    /// 只放行 <see cref="AllowedLaunchSchemePrefixes"/> 里的协议；显式拒绝
    /// <c>file://</c> / <c>http://</c> / <c>javascript:</c> / <c>cmd</c> 等一切其它写法，
    /// 含控制字符、超长、畸形多斜杠（<c>workbuddy:////evil</c>）或空主机名的值同样拒绝。
    /// 绝不退化成"看起来像 URI 就执行"。
    /// </para>
    /// </summary>
    public static bool IsAllowedLaunchUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        var value = uri.Trim();
        if (value.Length == 0 || value.Length > MaxLaunchUriLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        // scheme 后连续 3 个及以上 '/' 是典型的绕过构造，直接拒绝。
        if (HasMalformedSlashes(value))
        {
            return false;
        }

        // 必须先是一个结构合法的绝对 URI，且 host 非空，再比对协议白名单。
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        foreach (var prefix in AllowedLaunchSchemePrefixes)
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 协议名必须与白名单完全一致，防止 `workbuddy://` 被 `workbuddyx://` 之类绕过。
            var scheme = prefix[..prefix.IndexOf(':')];
            return string.Equals(parsed.Scheme, scheme, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>检测 <c>scheme:////</c> 这类畸形多斜杠（scheme 之后出现 3 个及以上连续 '/'）。</summary>
    public static bool HasMalformedSlashes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        // 从 "://" 之后的第一个 '/' 开始数（schemeEnd 指向 ':'，故 +1）。
        // 正常写法是 2 个斜杠；超过 2 个即畸形。
        var slashes = 0;
        for (var i = schemeEnd + 1; i < value.Length && value[i] == '/'; i++)
        {
            slashes++;
        }

        return slashes > 2;
    }

    private bool TryLaunchProtocol(string uri)
    {
        try
        {
            return LaunchUri(uri);
        }
        catch (Exception ex)
        {
            // 协议未注册 / 被组策略拦截 / 目标程序拒绝启动：一律回退窗口置顶。
            Log("protocol-launch exception " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>默认协议启动实现：仅用于已通过白名单校验的 URI。</summary>
    private static bool LaunchUriWithShell(string uri)
    {
        using var process = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        return true;
    }

    /// <summary>
    /// 在窗口已置顶之后追加标签页切换。只在目标进程是 chrome / msedge 且线索齐全时执行；
    /// 任何异常、超时、未命中都安静地保持"浏览器已置顶"这一结果。
    /// </summary>
    private async Task TrySwitchBrowserTabAsync(
        DesktopWindow target,
        IReadOnlyDictionary<string, string> payload,
        CancellationToken ct)
    {
        var switcher = TabSwitcher;
        if (switcher is null)
        {
            return;
        }

        var hint = BrowserTabHint.FromPayload(payload);
        // 只有 appHint（甚至连它都没有）时没有可匹配的标签页线索，直接跳过，省下 UIA 开销。
        if (hint.IsEmpty
            || (string.IsNullOrWhiteSpace(hint.TabTitle)
                && string.IsNullOrWhiteSpace(BrowserTabMatcher.DomainKeyword(hint.TabDomain))))
        {
            return;
        }

        var isChromium = WorkspaceWindowActivator.IsBrowserProcess(target.ProcessName);
        if (!isChromium || !hint.IsChromiumBrowser())
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TabSwitchTimeout);
        try
        {
            // 实现方若同步抛异常也必须被接住；外层再等一次，确保即便它忽略超时令牌也不会拖住调用方。
            var switchTask = switcher.TrySwitchTabAsync(target.Hwnd, hint, TabSwitchTimeout, timeoutCts.Token);
            var switched = await switchTask
                .WaitAsync(TabSwitchTimeout + TimeSpan.FromMilliseconds(100), ct)
                .ConfigureAwait(false);
            Log(switched ? "tab-switch ok" : "tab-switch miss");
        }
        catch (OperationCanceledException)
        {
            Log("tab-switch timeout");
        }
        catch (Exception ex)
        {
            Log("tab-switch exception " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public static IntPtr SelectWindow(IReadOnlyList<DesktopWindow> windows, IReadOnlyDictionary<string, string> payload)
    {
        return SelectBestWindow(windows, payload).Hwnd;
    }

    /// <summary>
    /// 与 <see cref="SelectWindow"/> 相同的打分，但返回整条窗口记录——
    /// 标签页切换需要知道目标进程名（chrome / msedge），只有句柄不够用。
    /// </summary>
    internal static DesktopWindow SelectBestWindow(
        IReadOnlyList<DesktopWindow> windows,
        IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);
        var appHint = NormalizeAppHint(Read(payload, "appHint"));
        var titleHint = Read(payload, "titleHint")?.Trim();
        var appName = Read(payload, "appName") ?? Read(payload, "appId");
        var processTarget = appHint is null ? NormalizeProcessName(appName) : MapToProcessName(appHint);

        // 浏览器类 appHint（chrome / edge / bitbrowser / browser）要跨 Chromium 进程匹配：
        // 比特浏览器会伪装成 Chrome UA 上报 appHint=chrome，若只认 chrome 进程，
        // 标题指向的 BitBrowser 窗口会被整池排除，最终误切到普通 Chrome。
        var browserPool = appHint is not null && BrowserTabMatcher.IsChromiumAppHint(appHint);

        DesktopWindow best = default;
        var bestScore = 0;
        var matchedCount = 0;
        DesktopWindow soleCandidate = default;
        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero || IsExcluded(window.ProcessName))
            {
                continue;
            }

            string? processName = window.ProcessName;
            var processMatched = browserPool
                ? WorkspaceWindowActivator.IsBrowserProcess(processName)
                : processTarget is null || ProcessMatches(processName, processTarget);
            if (!processMatched)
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
                soleCandidate = window;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = window;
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

        return default;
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
