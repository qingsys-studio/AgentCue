using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class TerminalWindowActivatorTests
{
    /// <summary>3 个 Windows Terminal 窗口共享同一个 PID，各自跑不同 CLI。</summary>
    private const int SharedTerminalPid = 9001;

    private static List<DesktopWindow> MultiWindowSet() =>
    [
        new(new IntPtr(101), "ProjectA - claude", "WindowsTerminal", SharedTerminalPid),
        new(new IntPtr(102), "ProjectB - opencode", "WindowsTerminal", SharedTerminalPid),
        new(new IntPtr(103), "PowerShell", "WindowsTerminal", SharedTerminalPid)
    ];

    [Fact]
    public async Task PreciseHwnd_IsUsedDirectly_AndOtherTerminalsAreNotStolen()
    {
        IntPtr activated = IntPtr.Zero;
        var activator = new TerminalWindowActivator(
            () => MultiWindowSet(),
            hwnd =>
            {
                activated = hwnd;
                return true;
            },
            _ => true);

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["terminalHwnd"] = "102",
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            },
            CancellationToken.None);

        Assert.True(ok);
        // 即便标题打分也能选出 102，这里要验证的是"精确句柄直达"这一条路径本身。
        Assert.Equal(new IntPtr(102), activated);
    }

    [Fact]
    public async Task PreciseHwnd_WinsEvenWhenTitleSuggestsAnotherWindow()
    {
        IntPtr activated = IntPtr.Zero;
        var activator = new TerminalWindowActivator(
            () => MultiWindowSet(),
            hwnd =>
            {
                activated = hwnd;
                return true;
            },
            _ => true);

        // 句柄指向 PowerShell 窗口，但 workspace/source 都指向 ProjectB：
        // 精确句柄优先，绝不能因为打分而切到别的终端。
        await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["terminalHwnd"] = "103",
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            },
            CancellationToken.None);

        Assert.Equal(new IntPtr(103), activated);
    }

    [Fact]
    public async Task PreciseHwnd_IsIgnoredWhenNoLongerVisible()
    {
        IntPtr activated = IntPtr.Zero;
        var activator = new TerminalWindowActivator(
            () => MultiWindowSet(),
            hwnd =>
            {
                activated = hwnd;
                return true;
            },
            hwnd => hwnd != new IntPtr(101));

        // 101 已不可见（窗口被关掉），回落到打分逻辑，应选中 ProjectB - opencode。
        await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["terminalHwnd"] = "101",
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            },
            CancellationToken.None);

        Assert.Equal(new IntPtr(102), activated);
    }

    [Fact]
    public void SelectByScore_PicksOpencodeWindowAmongThreeTerminals()
    {
        var hwnd = TerminalWindowActivator.SelectByScore(
            MultiWindowSet(),
            new Dictionary<string, string>
            {
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            });

        Assert.Equal(new IntPtr(102), hwnd);
    }

    [Fact]
    public void SelectByScore_PicksClaudeWindowAmongThreeTerminals()
    {
        var hwnd = TerminalWindowActivator.SelectByScore(
            MultiWindowSet(),
            new Dictionary<string, string>
            {
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "claude",
                ["workspacePath"] = @"E:\work\ProjectA"
            });

        Assert.Equal(new IntPtr(101), hwnd);
    }

    [Fact]
    public void SelectByScore_SourceIdAloneDisambiguates()
    {
        // 工作区名对不上任何一个窗口时，仅凭来源厂商仍可唯一命中。
        var hwnd = TerminalWindowActivator.SelectByScore(
            MultiWindowSet(),
            new Dictionary<string, string>
            {
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\Unknown"
            });

        Assert.Equal(new IntPtr(102), hwnd);
    }

    [Fact]
    public void SelectByScore_WorkspaceAloneDisambiguates()
    {
        // 来源是 codex（标题里没有 codex 字样）时，靠工作区名定位。
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(201), "ProjectA - bash", "WindowsTerminal", SharedTerminalPid),
            new(new IntPtr(202), "ProjectB - bash", "WindowsTerminal", SharedTerminalPid)
        };

        var hwnd = TerminalWindowActivator.SelectByScore(
            windows,
            new Dictionary<string, string>
            {
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "codex",
                ["workspacePath"] = @"E:\work\ProjectB"
            });

        Assert.Equal(new IntPtr(202), hwnd);
    }

    [Fact]
    public void SelectByScore_ReturnsSoleCandidate_WhenOnlyOneWindowOfThatTerminal()
    {
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(301), "随便一个标题", "pwsh", 5555),
            new(new IntPtr(302), "别的应用", "chrome", 6666)
        };

        var hwnd = TerminalWindowActivator.SelectByScore(
            windows,
            new Dictionary<string, string>
            {
                ["terminalPid"] = "5555",
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\Whatever"
            });

        Assert.Equal(new IntPtr(301), hwnd);
    }

    [Fact]
    public void SelectByScore_NeverReturnsExplorerOrAgentCue()
    {
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(401), "ProjectB - opencode", "explorer", SharedTerminalPid),
            new(new IntPtr(402), "ProjectB - opencode", "AgentCue.App", SharedTerminalPid)
        };

        var hwnd = TerminalWindowActivator.SelectByScore(
            windows,
            new Dictionary<string, string>
            {
                ["terminalPid"] = SharedTerminalPid.ToString(),
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            });

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public void SelectByScore_FallsBackToProcessNameWhenPidMissing()
    {
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(501), "ProjectA - claude", "WindowsTerminal", 1111),
            new(new IntPtr(502), "ProjectB - opencode", "WindowsTerminal", 2222),
            new(new IntPtr(503), "浏览器", "chrome", 3333)
        };

        var hwnd = TerminalWindowActivator.SelectByScore(
            windows,
            new Dictionary<string, string>
            {
                ["terminalProcess"] = "WindowsTerminal",
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            });

        Assert.Equal(new IntPtr(502), hwnd);
    }

    [Fact]
    public void SelectByScore_ReturnsZeroWhenTerminalHasNoMatchingWindow()
    {
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(601), "ProjectA - claude", "WindowsTerminal", 1111)
        };

        var hwnd = TerminalWindowActivator.SelectByScore(
            windows,
            new Dictionary<string, string>
            {
                ["terminalPid"] = "9999",
                ["sourceId"] = "opencode",
                ["workspacePath"] = @"E:\work\ProjectB"
            });

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public async Task ActivateAsync_FallsBackToAppWindowMatching()
    {
        IntPtr activated = IntPtr.Zero;
        var activator = new TerminalWindowActivator(
            () =>
            [
                new DesktopWindow(new IntPtr(701), "Cursor - demo", "Cursor", 7777),
                new DesktopWindow(new IntPtr(702), "别的窗口", "chrome", 7778)
            ],
            hwnd =>
            {
                activated = hwnd;
                return true;
            },
            _ => true);

        // 没有任何终端线索，只能靠兜底的 app-window 逻辑按 appHint 找。
        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["appHint"] = "Cursor",
                ["sourceId"] = "cursor"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(new IntPtr(701), activated);
    }

    [Fact]
    public async Task ActivateAsync_ReturnsFalseWhenNothingMatches()
    {
        var activator = new TerminalWindowActivator(
            () => [new DesktopWindow(new IntPtr(801), "无关窗口", "chrome", 8888)],
            _ => true,
            _ => true);

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["terminalPid"] = "1234",
                ["sourceId"] = "opencode"
            },
            CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public void CanHandle_IsCaseInsensitive_AndRejectsOtherRouteTypes()
    {
        var activator = new TerminalWindowActivator(() => [], _ => false, _ => false);

        Assert.True(activator.CanHandle("terminal"));
        Assert.True(activator.CanHandle("TERMINAL"));
        Assert.False(activator.CanHandle("app-window"));
        Assert.False(activator.CanHandle("workspace"));
        Assert.False(activator.CanHandle("hwnd"));
    }

    [Fact]
    public void Score_PrefersWorkspaceAndSourceOverProcessOnly()
    {
        var withBoth = TerminalWindowActivator.Score(
            new DesktopWindow(new IntPtr(1), "ProjectB - opencode", "WindowsTerminal", SharedTerminalPid),
            "ProjectB",
            "opencode");
        var processOnly = TerminalWindowActivator.Score(
            new DesktopWindow(new IntPtr(2), "PowerShell", "WindowsTerminal", SharedTerminalPid),
            "ProjectB",
            "opencode");

        Assert.True(withBoth > processOnly);
        Assert.Equal(
            TerminalWindowActivator.ProcessScore
                + TerminalWindowActivator.WorkspaceScore
                + TerminalWindowActivator.WorkspaceWordBoundaryBonus
                + TerminalWindowActivator.SourceScore,
            withBoth);
    }

    [Fact]
    public void Score_AwardsWordBoundaryBonusOnlyForStandaloneSegment()
    {
        var standalone = TerminalWindowActivator.Score(
            new DesktopWindow(new IntPtr(1), "ProjectB - opencode", "WindowsTerminal"),
            "ProjectB",
            "opencode");
        var embedded = TerminalWindowActivator.Score(
            new DesktopWindow(new IntPtr(2), "ProjectBX - opencode", "WindowsTerminal"),
            "ProjectB",
            "opencode");

        Assert.Equal(standalone - TerminalWindowActivator.WorkspaceWordBoundaryBonus, embedded);
    }

    [Theory]
    [InlineData("ProjectB - opencode", "ProjectB", true)]
    [InlineData("E:\\work\\ProjectB — opencode", "ProjectB", true)]
    [InlineData("ProjectBX - opencode", "ProjectB", false)]
    [InlineData("MyProjectB - opencode", "ProjectB", false)]
    [InlineData("no match here", "ProjectB", false)]
    public void ContainsAsWord_RequiresComponentBoundaries(string title, string needle, bool expected)
    {
        Assert.Equal(expected, TerminalWindowActivator.ContainsAsWord(title, needle));
    }
}
