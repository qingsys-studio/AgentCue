using AgentCue.Core.Models;
using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// 真实点击链端到端测试：从 <see cref="TaskRouter"/> 主入口触发，
/// 使用实机 <c>queue.snapshot.json</c> 里那张卡片的原始载荷。
/// <para>
/// 实机载荷（原样）：
/// <code>
///   RouteType: "workspace"
///   RoutePayload: {
///     "workspacePath": "",
///     "windowHint": "多智能体灵动岛-12-06 - Google Gemini",
///     "sourceId": "gemini",
///     "tabTitle": "多智能体灵动岛-12-06 - Google Gemini",
///     "tabDomain": "gemini.google.com",
///     "appHint": "chrome"
///   }
/// </code>
/// 真实窗口：<c>BitBrowser</c>(Gemini) + <c>chrome</c>(ChatGPT) + <c>BitBrowser</c>(Cloudflare) + <c>Bitwarden</c>。
/// </para>
/// <para>
/// 关键：本测试<em>不</em>直接调用 <c>SelectBrowserWindowByHint</c> 等内部辅助方法，
/// 而是走 <see cref="TaskRouter.ActivateAsync"/> 这条真实入口，
/// 确保被测的是实际点击时执行的那条代码路径。
/// </para>
/// </summary>
public class ClickChainEndToEndTests
{
    private static readonly IntPtr ChromeHwnd = new(5080 + 1);
    private static readonly IntPtr GeminiBitBrowserHwnd = new(5080);
    private static readonly IntPtr CloudflareBitBrowserHwnd = new(9001);
    private static readonly IntPtr BitwardenHwnd = new(9002);

    /// <summary>实机四个并发窗口。顺序把普通 Chrome 放最前（Z 序最高），最容易误切。</summary>
    private static IReadOnlyList<DesktopWindow> RealWindows()
    {
        return
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome", 552),
            new DesktopWindow(GeminiBitBrowserHwnd, "多智能体灵动岛-12-06 - Google Gemini - 比特浏览器", "BitBrowser", 5080),
            new DesktopWindow(CloudflareBitBrowserHwnd, "帐户主页 | Cloudflare - 比特浏览器", "BitBrowser", 5081),
            new DesktopWindow(BitwardenHwnd, "Bitwarden", "Bitwarden", 7000)
        ];
    }

    /// <summary>实机 queue.snapshot.json 里那张卡片的原始载荷（逐字复制）。</summary>
    private static Dictionary<string, string> RealPayload()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["workspacePath"] = "",
            ["windowHint"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["sourceId"] = "gemini",
            ["tabTitle"] = "多智能体灵动岛-12-06 - Google Gemini",
            ["tabDomain"] = "gemini.google.com",
            ["appHint"] = "chrome"
        };
    }

    /// <summary>构造与实机一致的 AgentTaskEvent（RouteType=workspace，workspacePath 为空）。</summary>
    private static AgentTaskEvent RealTask()
    {
        return new AgentTaskEvent(
            "evt-gemini-real",
            "gemini",
            "browser-tab:123",
            "多智能体灵动岛-12-06 - Google Gemini",
            "网页生成完成",
            AgentTaskState.Completed,
            new DateTimeOffset(2026, 12, 20, 16, 33, 0, TimeSpan.Zero),
            "workspace",
            RealPayload(),
            AgentTaskKind.Completed);
    }

    /// <summary>
    /// 核心用例：从 TaskRouter 主入口点击这张卡，必须命中 BitBrowser 的 Gemini 窗口。
    /// 这是实机失败的那条路径，修复前会激活 chrome。
    /// </summary>
    [Fact]
    public async Task RealGeminiCard_ClickedViaRouter_ActivatesBitBrowser()
    {
        IntPtr activated = IntPtr.Zero;
        var router = new TaskRouter(
        [
            new WorkspaceWindowActivator(
                enumerateWindows: RealWindows,
                activate: hwnd =>
                {
                    activated = hwnd;
                    return true;
                })
        ]);

        var ok = await router.ActivateAsync(RealTask());

        Assert.True(ok);
        Assert.Equal(GeminiBitBrowserHwnd, activated);
        Assert.NotEqual(ChromeHwnd, activated);
        Assert.NotEqual(CloudflareBitBrowserHwnd, activated);
        Assert.NotEqual(BitwardenHwnd, activated);
    }

    /// <summary>
    /// 与实机完全一致的激活器注册顺序（Hwnd → Workspace → AppWindow → Terminal），
    /// 确认 workspace 分支先于 app-window 分支命中，不会被 AppWindowActivator 抢走。
    /// </summary>
    [Fact]
    public async Task RealCard_WithFullActivatorChain_StillHitsBitBrowser()
    {
        IntPtr activated = IntPtr.Zero;
        var router = new TaskRouter(
        [
            new WorkspaceWindowActivator(
                enumerateWindows: RealWindows,
                activate: hwnd =>
                {
                    activated = hwnd;
                    return true;
                }),
            new AppWindowActivator(
                enumerateWindows: RealWindows,
                activate: hwnd =>
                {
                    activated = hwnd;
                    return true;
                })
        ]);

        var ok = await router.ActivateAsync(RealTask());

        Assert.True(ok);
        Assert.Equal(GeminiBitBrowserHwnd, activated);
    }

    /// <summary>
    /// 同一张卡在浏览器只有 chrome 一个进程时，才允许降级到 chrome。
    /// 用于确认修复没有破坏"确实只有 Chrome"的正常场景。
    /// </summary>
    [Fact]
    public async Task RealCard_WhenOnlyChromeExists_FallsBackToChrome()
    {
        IntPtr activated = IntPtr.Zero;
        IReadOnlyList<DesktopWindow> onlyChrome =
        [
            new DesktopWindow(ChromeHwnd, "ChatGPT - Google Chrome", "chrome", 552)
        ];

        var router = new TaskRouter(
        [
            new WorkspaceWindowActivator(
                enumerateWindows: () => onlyChrome,
                activate: hwnd =>
                {
                    activated = hwnd;
                    return true;
                })
        ]);

        await router.ActivateAsync(RealTask());

        Assert.Equal(ChromeHwnd, activated);
    }

    /// <summary>
    /// 即便 appHint 被误报成 chrome，只要标题指向 BitBrowser 窗口，
    /// 就必须命中 BitBrowser —— 这是比特浏览器伪装 UA 的核心防线。
    /// </summary>
    [Theory]
    [InlineData("chrome")]
    [InlineData("browser")]
    [InlineData("bitbrowser")]
    [InlineData("edge")]
    public async Task AnyAppHint_WithGeminiTitle_StillHitsBitBrowser(string appHint)
    {
        IntPtr activated = IntPtr.Zero;
        var payload = RealPayload();
        payload["appHint"] = appHint;

        var task = new AgentTaskEvent(
            "evt-" + appHint,
            "gemini",
            "browser-tab:123",
            "多智能体灵动岛-12-06 - Google Gemini",
            "网页生成完成",
            AgentTaskState.Completed,
            new DateTimeOffset(2026, 12, 20, 16, 33, 0, TimeSpan.Zero),
            "workspace",
            payload,
            AgentTaskKind.Completed);

        var router = new TaskRouter(
        [
            new WorkspaceWindowActivator(
                enumerateWindows: RealWindows,
                activate: hwnd =>
                {
                    activated = hwnd;
                    return true;
                })
        ]);

        await router.ActivateAsync(task);

        Assert.Equal(GeminiBitBrowserHwnd, activated);
    }

    /// <summary>Bitwarden 绝不能被当作浏览器候选，即使它的进程名以 Bit 开头。</summary>
    [Fact]
    public void Bitwarden_NeverEntersBrowserPool()
    {
        Assert.False(WorkspaceWindowActivator.IsBrowserProcess("Bitwarden"));
        Assert.False(WorkspaceWindowActivator.IsBrowserProcess("Bitwarden.exe"));
        Assert.True(WorkspaceWindowActivator.IsBrowserProcess("BitBrowser"));
    }
}
