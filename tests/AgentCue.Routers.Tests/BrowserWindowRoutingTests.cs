using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// 浏览器扩展事件的路由测试：按 <c>windowHint</c>（标签页标题）精确置顶窗口，
/// 未命中时降级到匹配的浏览器主窗口。
/// <para>
/// 覆盖 Chrome / Edge / 比特浏览器（含自定义 Chromium 内核进程名）。
/// 全部使用注入的窗口列表，不依赖任何真实浏览器进程。
/// </para>
/// </summary>
public class BrowserWindowRoutingTests
{
    private static readonly IntPtr ChromeA = new(101);
    private static readonly IntPtr ChromeB = new(102);
    private static readonly IntPtr EdgeHwnd = new(103);
    private static readonly IntPtr BitBrowserHwnd = new(104);
    private static readonly IntPtr BitCustomKernelHwnd = new(105);

    private static IReadOnlyList<DesktopWindow> Windows()
    {
        return
        [
            new DesktopWindow(ChromeA, "GitHub - Google Chrome", "chrome"),
            new DesktopWindow(ChromeB, "ChatGPT - 重构登录页 - Google Chrome", "chrome"),
            new DesktopWindow(EdgeHwnd, "Claude - 代码审查 - Microsoft Edge", "msedge"),
            new DesktopWindow(BitBrowserHwnd, "Gemini - 财务报表分析 - BitBrowser", "BitBrowser"),
            new DesktopWindow(BitCustomKernelHwnd, "Grok - 方案对比 - Chromium", "chromium")
        ];
    }

    private static Dictionary<string, string> Payload(
        string? windowHint,
        string appHint = "chrome",
        string sourceId = "chatgpt",
        string? tabDomain = null)
    {
        var payload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["appHint"] = appHint,
            ["sourceId"] = sourceId,
            ["windowHint"] = windowHint ?? string.Empty
        };
        if (tabDomain is not null)
        {
            payload["tabDomain"] = tabDomain;
        }

        return payload;
    }

    [Fact]
    public void Chrome_MatchesByTabTitle()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("ChatGPT - 重构登录页"));

        Assert.Equal(ChromeB, hwnd);
    }

    [Fact]
    public void Edge_MatchesByTabTitle()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("Claude - 代码审查", appHint: "msedge", sourceId: "claude"));

        Assert.Equal(EdgeHwnd, hwnd);
    }

    [Fact]
    public void BitBrowser_MatchesByTabTitle()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("Gemini - 财务报表分析", appHint: "bitbrowser", sourceId: "gemini"));

        Assert.Equal(BitBrowserHwnd, hwnd);
    }

    [Fact]
    public void BitBrowserCustomKernel_MatchesByTabTitle()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("Grok - 方案对比", appHint: "chromium", sourceId: "grok"));

        Assert.Equal(BitCustomKernelHwnd, hwnd);
    }

    /// <summary>标题未命中时降级到浏览器主窗口，而不是返回 0（完全不动）。</summary>
    [Fact]
    public void UnmatchedTitle_FallsBackToBrowserMainWindow()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("某个当前未打开的标签页"));

        // 枚举顺序里第一个浏览器窗口即主窗口。
        Assert.Equal(ChromeA, hwnd);
        Assert.NotEqual(IntPtr.Zero, hwnd);
    }

    /// <summary>非浏览器来源不参与浏览器路由，避免把任务跳到同名文档窗口。</summary>
    [Fact]
    public void NonBrowserSource_ReturnsZero()
    {
        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            Windows(),
            Payload("ChatGPT - 重构登录页", appHint: "notepad", sourceId: "notepad"));

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    /// <summary>
    /// 空提示时按 appHint 降级到对应浏览器主窗口。
    /// <para>
    /// 这是本轮明确的行为变更：此前返回 <c>IntPtr.Zero</c>（完全不动），
    /// 但浏览器来源的点击至少应把用户带到正确的浏览器，因此改为降级激活。
    /// </para>
    /// </summary>
    [Fact]
    public void EmptyHint_FallsBackToAppHintBrowser()
    {
        // 空 hint：降级到 chrome 主窗口。
        Assert.Equal(
            ChromeA,
            WorkspaceWindowActivator.SelectBrowserWindowByHint(Windows(), Payload(null)));

        // 纯空白同样降级。
        Assert.Equal(
            ChromeA,
            WorkspaceWindowActivator.SelectBrowserWindowByHint(Windows(), Payload("   ")));
    }

    /// <summary>没有浏览器窗口时返回 0。</summary>
    [Fact]
    public void NoBrowserWindows_ReturnsZero()
    {
        IReadOnlyList<DesktopWindow> onlyEditors =
        [
            new DesktopWindow(new IntPtr(201), "026-AgentCue - Cursor", "Cursor")
        ];

        var hwnd = WorkspaceWindowActivator.SelectBrowserWindowByHint(
            onlyEditors,
            Payload("ChatGPT - 重构登录页"));

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    /// <summary>
    /// 浏览器事件没有 workspacePath，走 workspace 路由时也必须能命中，
    /// 而不是像编辑器事件那样因缺目录名直接放弃。
    /// </summary>
    [Fact]
    public void SelectWindow_WithoutWorkspacePath_StillRoutesToBrowser()
    {
        var hwnd = WorkspaceWindowActivator.SelectWindow(
            Windows(),
            Payload("ChatGPT - 重构登录页", sourceId: "chatgpt"));

        Assert.Equal(ChromeB, hwnd);
    }

    [Theory]
    [InlineData("chrome", true)]
    [InlineData("msedge", true)]
    [InlineData("edge", true)]
    [InlineData("chromium", true)]
    [InlineData("bitbrowser", true)]
    [InlineData("BitBrowser", true)]
    [InlineData("bit browser", true)]
    [InlineData("比特浏览器", true)]
    [InlineData("firefox", false)]
    [InlineData("notepad", false)]
    [InlineData(null, false)]
    public void IsChromiumAppHint_CoversBitBrowserAndCustomKernels(string? appHint, bool expected)
    {
        Assert.Equal(expected, BrowserTabMatcher.IsChromiumAppHint(appHint));
    }
}
