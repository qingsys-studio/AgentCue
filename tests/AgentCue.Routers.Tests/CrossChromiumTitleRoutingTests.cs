using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// 跨 Chromium 进程按标题精确匹配的回归测试。
/// <para>
/// 实测场景（Windows 顶层窗口，四个并发进程）：
/// <code>
///   chrome       "ChatGPT - Google Chrome"
///   BitBrowser   "多智能体灵动岛-12-06 - Google Gemini - 比特浏览器"   ← 目标
///   BitBrowser   "帐户主页 | ... | Cloudflare - 比特浏览器"            ← 同进程另一个环境，不可命中
///   Bitwarden    "Bitwarden"                                          ← 严禁误匹配
/// </code>
/// 比特浏览器会伪装成 Chrome UA 上报 <c>appHint="chrome"</c>，因此修复前候选池
/// 只含 <c>chrome</c> 进程，Gemini 标签页永远匹配不到，最终误切到普通 Chrome。
/// </para>
/// </summary>
public class CrossChromiumTitleRoutingTests
{
    private static readonly IntPtr ChromeHwnd = new(201);
    private static readonly IntPtr GeminiBitBrowserHwnd = new(202);
    private static readonly IntPtr CloudflareBitBrowserHwnd = new(203);
    private static readonly IntPtr BitwardenHwnd = new(204);

    /// <summary>四个并发进程，顺序刻意把普通 Chrome 放在最前（Z 序最高）。</summary>
    private static IReadOnlyList<DesktopWindow> FourProcesses()
    {
        return
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome"),
            new DesktopWindow(GeminiBitBrowserHwnd, "多智能体灵动岛-12-06 - Google Gemini - 比特浏览器", "BitBrowser"),
            new DesktopWindow(CloudflareBitBrowserHwnd, "帐户主页 | ... | Cloudflare - 比特浏览器", "BitBrowser"),
            new DesktopWindow(BitwardenHwnd, "Bitwarden", "Bitwarden")
        ];
    }

    private static Dictionary<string, string> Payload(
        string? windowHint,
        string appHint,
        string sourceId = "gemini",
        string? envLabel = null)
    {
        var payload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["appHint"] = appHint,
            ["sourceId"] = sourceId,
            ["windowHint"] = windowHint ?? string.Empty
        };

        if (envLabel is not null)
        {
            payload["envLabel"] = envLabel;
        }

        return payload;
    }

    /// <summary>
    /// 核心用例：appHint=chrome（比特浏览器伪装的 UA），标题指向 Gemini 标签页，
    /// 必须精准命中 BitBrowser 的 Gemini 窗口。
    /// </summary>
    [Fact]
    public void AppHintChrome_WithGeminiTitle_HitsBitBrowserWindow()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("多智能体灵动岛-12-06 - Google Gemini", appHint: "chrome"));

        Assert.Equal(GeminiBitBrowserHwnd, hwnd);
        Assert.NotEqual(ChromeHwnd, hwnd);
        Assert.NotEqual(CloudflareBitBrowserHwnd, hwnd);
        Assert.NotEqual(BitwardenHwnd, hwnd);
    }

    /// <summary>appHint="browser" 这种通用标识同样要能跨进程命中。</summary>
    [Fact]
    public void AppHintBrowser_WithGeminiTitle_HitsBitBrowserWindow()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("多智能体灵动岛-12-06 - Google Gemini", appHint: "browser"));

        Assert.Equal(GeminiBitBrowserHwnd, hwnd);
    }

    /// <summary>标题带完整后缀时也要命中（后缀差异不应影响匹配）。</summary>
    [Theory]
    [InlineData("多智能体灵动岛-12-06 - Google Gemini - 比特浏览器")]
    [InlineData("多智能体灵动岛-12-06 - Google Gemini")]
    public void TitleWithOrWithoutSuffix_BothHit(string hint)
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload(hint, appHint: "chrome"));

        Assert.Equal(GeminiBitBrowserHwnd, hwnd);
    }

    /// <summary>ChatGPT 标题必须命中普通 Chrome，不能因跨进程池扩大而错乱。</summary>
    [Fact]
    public void ChatGptTitle_HitsPlainChrome()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("ChatGPT", appHint: "chrome", sourceId: "chatgpt"));

        Assert.Equal(ChromeHwnd, hwnd);
    }

    /// <summary>
    /// 标题只指向 Cloudflare 环境时，必须命中那个 BitBrowser 窗口，
    /// 而不是同一进程里的 Gemini 窗口。
    /// </summary>
    [Fact]
    public void CloudflareTitle_HitsThatBitBrowserWindow()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("Cloudflare", appHint: "bitbrowser", sourceId: "browser"));

        Assert.Equal(CloudflareBitBrowserHwnd, hwnd);
        Assert.NotEqual(GeminiBitBrowserHwnd, hwnd);
    }

    /// <summary>Bitwarden 绝不能进入候选池，即使标题里含 "Bit" 也不能命中。</summary>
    [Fact]
    public void Bitwarden_IsNeverMatched()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("Bitwarden", appHint: "browser", sourceId: "browser"));

        Assert.NotEqual(BitwardenHwnd, hwnd);
    }

    /// <summary>所有浏览器窗口都没命中标题时，才按 appHint 降级到对应浏览器主窗口。</summary>
    [Fact]
    public void NoTitleMatch_FallsBackToAppHintBrowser()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            FourProcesses(),
            Payload("完全不存在的标签页", appHint: "chrome"));

        // 降级到 chrome 主窗口，而不是第一个枚举到的窗口（虽然是同一个，但语义明确）。
        Assert.Equal(ChromeHwnd, hwnd);
    }

    /// <summary>
    /// 环境备注参与细分：两个 BitBrowser 窗口标题都含 Gemini 时，按备注择优。
    /// 这是比特浏览器多环境的真实情形——同一进程开了多个环境，标题结构相同。
    /// </summary>
    [Fact]
    public void EnvLabel_DisambiguatesBetweenTwoGeminiWindows()
    {
        var envA = new IntPtr(211);
        var envB = new IntPtr(212);
        IReadOnlyList<DesktopWindow> twoGemini =
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome"),
            new DesktopWindow(envA, "环境A - Google Gemini - 比特浏览器", "BitBrowser"),
            new DesktopWindow(envB, "环境B - Google Gemini - 比特浏览器", "BitBrowser")
        ];

        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            twoGemini,
            Payload("Google Gemini", appHint: "chrome", envLabel: "环境B"));

        Assert.Equal(envB, hwnd);
        Assert.NotEqual(envA, hwnd);
    }

    /// <summary>没有备注时，多个同标题窗口取 Z 序最靠前者，不返回 0。</summary>
    [Fact]
    public void MultipleTitleMatches_WithoutEnvLabel_PicksFirst()
    {
        var envA = new IntPtr(211);
        var envB = new IntPtr(212);
        IReadOnlyList<DesktopWindow> twoGemini =
        [
            new DesktopWindow(envA, "环境A - Google Gemini - 比特浏览器", "BitBrowser"),
            new DesktopWindow(envB, "环境B - Google Gemini - 比特浏览器", "BitBrowser")
        ];

        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            twoGemini,
            Payload("Google Gemini", appHint: "chrome"));

        Assert.Equal(envA, hwnd);
    }

    /// <summary>各主流 Chromium 进程名都要被识别为浏览器候选。</summary>
    [Theory]
    [InlineData("chrome", true)]
    [InlineData("msedge", true)]
    [InlineData("BitBrowser", true)]
    [InlineData("brave", true)]
    [InlineData("vivaldi", true)]
    [InlineData("opera", true)]
    [InlineData("chromium", true)]
    [InlineData("Bitwarden", false)]
    [InlineData("firefox", false)]
    [InlineData("notepad", false)]
    public void BrowserProcessPool_CoversMainstreamChromium(string processName, bool expected)
    {
        Assert.Equal(expected, WorkspaceWindowActivator.IsBrowserProcess(processName));
    }

    [Fact]
    public void DevToolsWindow_IsExcludedFromBrowserCandidates()
    {
        var devToolsHwnd = new IntPtr(205);
        IReadOnlyList<DesktopWindow> windows =
        [
            new DesktopWindow(devToolsHwnd, "DevTools - gemini.google.com/app", "BitBrowser"),
            new DesktopWindow(GeminiBitBrowserHwnd, "多智能体灵动岛-12-06 - Google Gemini - 比特浏览器", "BitBrowser"),
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome")
        ];

        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            windows,
            Payload("多智能体灵动岛-12-06 - Google Gemini", appHint: "browser"));

        Assert.Equal(GeminiBitBrowserHwnd, hwnd);
        Assert.NotEqual(devToolsHwnd, hwnd);
    }

    [Fact]
    public async Task BackgroundTabInBitBrowser_LocatedViaUiaSwitcher_DoesNotFallbackToChrome()
    {
        var devToolsHwnd = new IntPtr(205);
        IReadOnlyList<DesktopWindow> windows =
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome", 552),
            new DesktopWindow(devToolsHwnd, "DevTools - gemini.google.com", "BitBrowser", 5080),
            // BitBrowser 当前已切到别的标签页，窗口标题不再含 Gemini。
            new DesktopWindow(GeminiBitBrowserHwnd, "新标签页 - 比特浏览器", "BitBrowser", 5080),
            new DesktopWindow(BitwardenHwnd, "Bitwarden", "Bitwarden", 9999)
        ];

        IntPtr activatedHwnd = IntPtr.Zero;
        var logs = new List<string>();
        var activator = new WorkspaceWindowActivator(
            enumerateWindows: () => windows,
            activate: hwnd =>
            {
                activatedHwnd = hwnd;
                return true;
            },
            log: logs.Add,
            tabSwitcher: new StubTabSwitcher(GeminiBitBrowserHwnd));

        var payload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["workspacePath"] = "",
            ["windowHint"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["tabTitle"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["tabDomain"] = "gemini.google.com",
            ["sourceId"] = "gemini",
            ["appHint"] = "browser"
        };

        var ok = await activator.ActivateAsync(payload, CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(GeminiBitBrowserHwnd, activatedHwnd);
        Assert.Contains(logs, line =>
            line.Contains("rule=uia-tab-match", StringComparison.Ordinal)
            && line.Contains("tabSwitched=1", StringComparison.Ordinal)
            && line.Contains("target=BitBrowser", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EditorRoute_AfterBrowserFallback_LogsEditorBranchWithoutStaleRule()
    {
        var editorHwnd = new IntPtr(301);
        IReadOnlyList<DesktopWindow> windows =
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome", 552),
            new DesktopWindow(editorHwnd, "026-AgentCue - Antigravity", "Antigravity", 777)
        ];

        var logs = new List<string>();
        var activator = new WorkspaceWindowActivator(
            enumerateWindows: () => windows,
            activate: _ => true,
            log: logs.Add);

        // 先触发一次浏览器降级（设置 LastHitRule = fallback-apphint）。
        await activator.ActivateAsync(
            Payload("不存在的标题", appHint: "chrome"),
            CancellationToken.None);

        logs.Clear();
        await activator.ActivateAsync(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["workspacePath"] = @"E:\work\026-AgentCue",
                ["windowHint"] = "Antigravity",
                ["sourceId"] = "antigravity"
            },
            CancellationToken.None);

        var line = Assert.Single(logs);
        Assert.Contains("branch=editor/terminal", line, StringComparison.Ordinal);
        Assert.Contains("rule=workspace-title", line, StringComparison.Ordinal);
        Assert.DoesNotContain("fallback-apphint", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtensionFocusDispatch_SwitchesTabAndReEnumeratesWindowTitle_HitsBitBrowser()
    {
        var switched = false;
        IntPtr activatedHwnd = IntPtr.Zero;
        var logs = new List<string>();
        var activator = new WorkspaceWindowActivator(
            enumerateWindows: () =>
            [
                new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome", 552),
                new DesktopWindow(
                    GeminiBitBrowserHwnd,
                    switched
                        ? "多智能体灵动岛-12-06 - Google Gemini - 比特浏览器"
                        : "新标签页 - 比特浏览器",
                    "BitBrowser",
                    5080)
            ],
            activate: hwnd =>
            {
                activatedHwnd = hwnd;
                return true;
            },
            log: logs.Add,
            dispatchBrowserFocus: (clientId, tabId, windowId) =>
            {
                if (clientId == "bit-env-1" && tabId == 142 && windowId == 88)
                {
                    switched = true;
                    return true;
                }

                return false;
            });

        var payload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["workspacePath"] = "",
            ["windowHint"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["tabTitle"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["tabDomain"] = "gemini.google.com",
            ["sourceId"] = "gemini",
            ["appHint"] = "browser",
            ["clientId"] = "bit-env-1",
            ["tabId"] = "142",
            ["windowId"] = "88"
        };

        var ok = await activator.ActivateAsync(payload, CancellationToken.None);

        Assert.True(ok);
        Assert.True(switched);
        Assert.Equal(GeminiBitBrowserHwnd, activatedHwnd);
        Assert.Contains(logs, line =>
            line.Contains("extFocus=1", StringComparison.Ordinal)
            && line.Contains("target=BitBrowser", StringComparison.Ordinal));
    }

    private sealed class StubTabSwitcher(IntPtr matchingHwnd) : IBrowserTabSwitcher
    {
        public Task<bool> TrySwitchTabAsync(
            IntPtr browserHwnd,
            BrowserTabHint hint,
            TimeSpan timeout,
            CancellationToken ct)
        {
            return Task.FromResult(browserHwnd == matchingHwnd);
        }
    }
}
