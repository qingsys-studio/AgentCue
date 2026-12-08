using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// 协议直达与标签页渐进切换的路由层行为测试。
/// <para>
/// 全部使用注入的假窗口枚举 / 假激活 / 假协议启动 / 假切换器，
/// 不启动任何真实进程、不触碰真实浏览器或注册表。
/// </para>
/// </summary>
public class AppWindowActivatorDeepLinkTests
{
    private static readonly IntPtr WorkBuddyHwnd = new(71);
    private static readonly IntPtr ChromeHwnd = new(72);

    private const string WorkBuddyPayloadLaunch =
        "workbuddy://task-notification?sessionId=abc123&taskId=42";

    [Fact]
    public void IsAllowedLaunchUri_OnlyAcceptsWorkBuddy()
    {
        Assert.True(AppWindowActivator.IsAllowedLaunchUri("workbuddy://task-notification?sessionId=abc"));
        Assert.True(AppWindowActivator.IsAllowedLaunchUri("WORKBUDDY://task"));

        // 任何非白名单协议都必须拒绝——这是唯一的安全闸门。
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("file:///C:/Windows/System32/cmd.exe"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("http://evil.example.com"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("https://evil.example.com"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("javascript:alert(1)"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("cmd"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("ms-settings:privacy"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("workbuddyx://task"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("workbuddy:"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri(""));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("   "));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri(null));
    }

    [Fact]
    public void IsAllowedLaunchUri_RejectsControlCharactersAndOverlongValues()
    {
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("workbuddy://task\r\n--evil"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri("workbuddy://task\u0000"));
        Assert.False(AppWindowActivator.IsAllowedLaunchUri(
            "workbuddy://task?id=" + new string('a', AppWindowActivator.MaxLaunchUriLength)));
    }

    [Theory]
    [InlineData("workbuddy:////evil")]
    [InlineData("workbuddy://///evil")]
    [InlineData("workbuddy:///x")]
    [InlineData("workbuddy://")]
    public void IsAllowedLaunchUri_RejectsMalformedOrHostless(string uri)
    {
        // P2-5：Uri.TryCreate 对多斜杠是宽松的，必须靠显式规则拦住。
        Assert.False(AppWindowActivator.IsAllowedLaunchUri(uri));
    }

    [Fact]
    public void HasMalformedSlashes_DetectsTripleSlash()
    {
        Assert.True(AppWindowActivator.HasMalformedSlashes("workbuddy:///x"));
        Assert.True(AppWindowActivator.HasMalformedSlashes("workbuddy:////evil"));
        Assert.False(AppWindowActivator.HasMalformedSlashes("workbuddy://task"));
        Assert.False(AppWindowActivator.HasMalformedSlashes("workbuddy://x/y"));
        Assert.False(AppWindowActivator.HasMalformedSlashes("no-scheme"));
        Assert.False(AppWindowActivator.HasMalformedSlashes(null));
    }

    [Fact]
    public async Task AllowedLaunchUri_LaunchesProtocol_AndSkipsWindowActivation()
    {
        var launched = new List<string>();
        var activated = new List<IntPtr>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(WorkBuddyHwnd, "WorkBuddy", "WorkBuddy")],
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            uri =>
            {
                launched.Add(uri);
                return true;
            },
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["titleHint"] = "WorkBuddy",
                ["launchUri"] = WorkBuddyPayloadLaunch
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal([WorkBuddyPayloadLaunch], launched);
        // 直达成功就不需要再枚举/置顶窗口。
        Assert.Empty(activated);
    }

    [Fact]
    public async Task ProtocolLaunchFailure_FallsBackToWindowActivation()
    {
        var logs = new List<string>();
        var activated = new List<IntPtr>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(WorkBuddyHwnd, "WorkBuddy", "WorkBuddy")],
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            _ => throw new InvalidOperationException("protocol not registered"),
            log: logs.Add);

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["launchUri"] = WorkBuddyPayloadLaunch
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal([WorkBuddyHwnd], activated);
        Assert.Contains(logs, line => line.Contains("protocol-launch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProtocolLaunchReturningFalse_AlsoFallsBack()
    {
        var activated = new List<IntPtr>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(WorkBuddyHwnd, "WorkBuddy", "WorkBuddy")],
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            _ => false,
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["launchUri"] = WorkBuddyPayloadLaunch
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal([WorkBuddyHwnd], activated);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("http://evil.example.com/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("cmd")]
    public async Task NonWhitelistedLaunchUri_NeverCallsLauncher(string uri)
    {
        var launched = new List<string>();
        var activated = new List<IntPtr>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(WorkBuddyHwnd, "WorkBuddy", "WorkBuddy")],
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            value =>
            {
                launched.Add(value);
                return true;
            },
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["launchUri"] = uri
            },
            CancellationToken.None);

        // 非法协议绝不启动，但提醒本身仍要通过"窗口置顶"送达。
        Assert.True(ok);
        Assert.Empty(launched);
        Assert.Equal([WorkBuddyHwnd], activated);
    }

    [Fact]
    public async Task NoLaunchUri_SkipsProtocolPathEntirely()
    {
        var launched = new List<string>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Gemini - Google Chrome", "chrome")],
            _ => true,
            uri =>
            {
                launched.Add(uri);
                return true;
            },
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["titleHint"] = "Gemini"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Empty(launched);
    }

    [Fact]
    public async Task ChromeActivation_InvokesTabSwitcher()
    {
        var switcher = new RecordingSwitcher(result: true);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Google Gemini - Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["titleHint"] = "Gemini",
                ["tabTitle"] = "Gemini",
                ["tabDomain"] = "gemini.google.com"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(1, switcher.Calls);
        Assert.Equal(ChromeHwnd, switcher.LastHwnd);
        Assert.Equal("Gemini", switcher.LastHint.TabTitle);
        Assert.Equal("gemini.google.com", switcher.LastHint.TabDomain);
        Assert.True(switcher.LastTimeout <= AppWindowActivator.DefaultTabSwitchTimeout);
    }

    [Fact]
    public async Task MsEdgeActivation_InvokesTabSwitcher()
    {
        var switcher = new RecordingSwitcher(result: true);
        var edge = new IntPtr(73);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(edge, "Claude - Microsoft Edge", "msedge")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "msedge",
                ["titleHint"] = "Claude",
                ["tabTitle"] = "Claude",
                ["tabDomain"] = "claude.ai"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(1, switcher.Calls);
    }

    [Fact]
    public async Task TabSwitchFailure_DoesNotFailActivation()
    {
        var switcher = new RecordingSwitcher(result: false);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "ChatGPT - Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "ChatGPT",
                ["tabDomain"] = "chatgpt.com"
            },
            CancellationToken.None);

        // 标签页没切成功，但窗口已置顶，整体仍算成功。
        Assert.True(ok);
        Assert.Equal(1, switcher.Calls);
    }

    [Fact]
    public async Task TabSwitchException_DoesNotFailActivation()
    {
        var switcher = new RecordingSwitcher(throwOnCall: true);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "ChatGPT - Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "ChatGPT"
            },
            CancellationToken.None);

        Assert.True(ok);
    }

    [Fact]
    public async Task TabSwitchTimeout_DoesNotBlockOrFailActivation()
    {
        // 恶意/卡死的实现方：完全忽略超时令牌，也绝不能拖住调用方。
        var switcher = new RecordingSwitcher(delay: TimeSpan.FromSeconds(5));
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Gemini - Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { },
            tabSwitchTimeout: TimeSpan.FromMilliseconds(60));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "Gemini"
            },
            CancellationToken.None);
        sw.Stop();

        Assert.True(ok);
        // 预算 60ms + 100ms 余量，必须远快于实现方自己的 5 秒。
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), "标签页切换超时未生效: " + sw.Elapsed);
    }

    [Fact]
    public async Task NonChromiumWindow_SkipsTabSwitcher()
    {
        var switcher = new RecordingSwitcher(result: true);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(WorkBuddyHwnd, "WorkBuddy", "WorkBuddy")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["tabTitle"] = "Gemini",
                ["tabDomain"] = "gemini.google.com"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(0, switcher.Calls);
    }

    [Fact]
    public async Task EmptyTabHint_SkipsTabSwitcher()
    {
        var switcher = new RecordingSwitcher(result: true);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string> { ["appHint"] = "chrome" },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(0, switcher.Calls);
    }

    [Fact]
    public async Task NoWindowFound_ReportsFailure_WithoutLaunchingProtocol()
    {
        var launched = new List<string>();
        var activator = new AppWindowActivator(
            () => [],
            _ => true,
            uri =>
            {
                launched.Add(uri);
                return false;
            },
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "workbuddy",
                ["launchUri"] = WorkBuddyPayloadLaunch
            },
            CancellationToken.None);

        Assert.False(ok);
        Assert.Single(launched);
    }

    [Fact]
    public async Task DefaultConstruction_HasNoTabSwitcher()
    {
        // 默认构造（既有行为）不装配切换器，保证不影响其它调用点。
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Chrome", "chrome")],
            _ => true,
            log: _ => { });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "Gemini"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Null(activator.TabSwitcher);
        Assert.Equal(AppWindowActivator.DefaultTabSwitchTimeout, activator.TabSwitchTimeout);
    }

    [Fact]
    public async Task MinimizedBrowser_WaitsSettleDelayBeforeTabSwitch()
    {
        // 回归：从最小化恢复后，Chromium UIA 标签树需要重建时间。
        // 必须"先置顶 → 等待 → 再切换"，否则首次枚举拿到空树（运行期 no-tabitem 的根因）。
        var switcher = new RecordingSwitcher(result: true);
        var order = new List<string>();
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Gemini - Chrome", "chrome")],
            hwnd =>
            {
                order.Add("activate");
                return true;
            },
            _ => false,
            new RecordingSwitcherWrapper(switcher, order.Add),
            message =>
            {
                // 恢复等待是通过日志 "tab-switch settle-after-restore" 留痕的。
                if (message.Contains("settle-after-restore", StringComparison.Ordinal))
                {
                    order.Add("settle");
                }
            },
            isMinimized: _ => true,
            restoreSettleDelay: TimeSpan.FromMilliseconds(80));

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "Gemini"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(1, switcher.Calls);
        Assert.Equal("activate", order[0]);
        Assert.Equal("settle", order[1]);
        Assert.Equal("switch", order[2]);
    }

    [Fact]
    public async Task NonMinimizedBrowser_SkipsSettleDelay()
    {
        // 窗口本来就可见：不需要等待，避免每次点击都白等 80ms。
        var switcher = new RecordingSwitcher(result: true);
        var activator = new AppWindowActivator(
            () => [new DesktopWindow(ChromeHwnd, "Gemini - Chrome", "chrome")],
            _ => true,
            _ => false,
            switcher,
            _ => { },
            isMinimized: _ => false,
            restoreSettleDelay: TimeSpan.FromMilliseconds(80));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "chrome",
                ["tabTitle"] = "Gemini"
            },
            CancellationToken.None);
        sw.Stop();

        Assert.True(ok);
        Assert.Equal(1, switcher.Calls);
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(70), "非最小化不应有额外等待: " + sw.Elapsed);
    }

    [Fact]
    public void DefaultRestoreSettleDelay_IsEightyMilliseconds()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(80), AppWindowActivator.DefaultRestoreSettleDelay);
    }

    private sealed class RecordingSwitcherWrapper : IBrowserTabSwitcher
    {
        private readonly RecordingSwitcher _inner;
        private readonly Action<string> _onSettle;

        public RecordingSwitcherWrapper(RecordingSwitcher inner, Action<string> onSettle)
        {
            _inner = inner;
            _onSettle = onSettle;
        }

        public Task<bool> TrySwitchTabAsync(
            IntPtr browserHwnd,
            BrowserTabHint hint,
            TimeSpan timeout,
            CancellationToken ct)
        {
            _onSettle("switch");
            return _inner.TrySwitchTabAsync(browserHwnd, hint, timeout, ct);
        }
    }

    private sealed class RecordingSwitcher : IBrowserTabSwitcher
    {
        private readonly bool _result;
        private readonly bool _throw;
        private readonly TimeSpan _delay;

        public RecordingSwitcher(
            bool result = true,
            bool throwOnCall = false,
            TimeSpan? delay = null)
        {
            _result = result;
            _throw = throwOnCall;
            _delay = delay ?? TimeSpan.Zero;
        }

        public int Calls { get; private set; }

        public IntPtr LastHwnd { get; private set; }

        public BrowserTabHint LastHint { get; private set; }

        public TimeSpan LastTimeout { get; private set; }

        public async Task<bool> TrySwitchTabAsync(
            IntPtr browserHwnd,
            BrowserTabHint hint,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Calls++;
            LastHwnd = browserHwnd;
            LastHint = hint;
            LastTimeout = timeout;

            if (_throw)
            {
                throw new InvalidOperationException("uia exploded");
            }

            if (_delay > TimeSpan.Zero)
            {
                // 刻意不响应 ct：验证调用方自己有硬超时兜底。
                await Task.Delay(_delay, CancellationToken.None);
            }

            return _result;
        }
    }
}
