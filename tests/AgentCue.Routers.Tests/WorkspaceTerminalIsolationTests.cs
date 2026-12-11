using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// workspace 路由的终端隔离回归测试。
/// <para>
/// 真实故障：Cursor 任务完成后点击灵动岛卡片，跳出来的是 PowerShell 黑窗。
/// 根因是 workspace 路由在按工程目录名打分时，把标题里同样含工程名的
/// 终端窗口（PowerShell / Windows Terminal）选为目标。
/// </para>
/// <para>
/// 这里的核心约定：<b>workspace 路由永不允许激活终端类进程</b>，
/// 即便它的标题精确等于工程名；来源为 cursor 时还必须严格落在 Cursor 进程内。
/// </para>
/// </summary>
public class WorkspaceTerminalIsolationTests
{
    private const string WorkspacePath = @"E:\01_Work\01_PersonalProjects\007-family-growth-bank\ProjectA";

    private static Dictionary<string, string> CursorPayload()
    {
        return new Dictionary<string, string>
        {
            ["workspacePath"] = WorkspacePath,
            ["windowHint"] = "Cursor",
            ["sourceId"] = "cursor"
        };
    }

    [Fact]
    public void CursorSource_PrefersCursor_OverExactMatchPowerShell()
    {
        // 冲突场景：powershell 窗口标题精确等于 "ProjectA"，Cursor 窗口是编辑器标题。
        var powerShell = new IntPtr(11);
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(powerShell, "ProjectA", "powershell"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            CursorPayload());

        Assert.Equal(cursor, hwnd);
        Assert.NotEqual(powerShell, hwnd);
    }

    [Fact]
    public void CursorSource_RejectsPowerShell_EvenWhenItMatchesBetter()
    {
        // 更极端：powershell 标题命中"夹在连字符之间"的最高分形态，
        // Cursor 标题完全不含工程名。仍然必须选 Cursor。
        var powerShell = new IntPtr(11);
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(powerShell, "docs - ProjectA - powershell", "powershell"),
                new DesktopWindow(cursor, "Grok Build 3.33.23", "Cursor")
            ],
            CursorPayload());

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public void CursorSource_FallsBackToCursor_WhenOnlyPowerShellMatchesFolder()
    {
        // 兜底场景：只有 powershell 标题含 "ProjectA"，Cursor 窗口不含。
        var powerShell = new IntPtr(11);
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(powerShell, "ProjectA - Windows PowerShell", "powershell"),
                new DesktopWindow(cursor, "欢迎使用", "Cursor")
            ],
            CursorPayload());

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public void CursorSource_SkipsWindowsTerminalAndConhost()
    {
        // 终端家族整体排除：WindowsTerminal / conhost / pwsh / cmd 都不许命中。
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "WindowsTerminal"),
                new DesktopWindow(new IntPtr(12), "ProjectA", "conhost"),
                new DesktopWindow(new IntPtr(13), "ProjectA", "pwsh"),
                new DesktopWindow(new IntPtr(14), "ProjectA", "cmd"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            CursorPayload());

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public void CursorSource_ReturnsZero_WhenNoCursorWindowExists()
    {
        // 一个 Cursor 窗口都没有时，宁可返回 0（激活失败、由上层提示），
        // 也绝不跨进程去点终端黑窗。
        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA - Windows PowerShell", "powershell"),
                new DesktopWindow(new IntPtr(12), "ProjectA", "WindowsTerminal")
            ],
            CursorPayload());

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public void MultipleCursorWindows_PicksMatchingFolder_NotTerminal()
    {
        // 多开 Cursor：仍按工程目录名在 Cursor 进程集合内择优。
        var other = new IntPtr(31);
        var target = new IntPtr(32);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "powershell"),
                new DesktopWindow(other, "README.md - ProjectB - Cursor", "Cursor"),
                new DesktopWindow(target, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            CursorPayload());

        Assert.Equal(target, hwnd);
    }

    [Fact]
    public void TerminalWindowHint_IsIgnoredForWorkspaceRoute()
    {
        // 外部误传 terminal 类 windowHint 时，workspace 路由不应被它带偏。
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "powershell"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            new Dictionary<string, string>
            {
                ["workspacePath"] = WorkspacePath,
                ["windowHint"] = "WindowsTerminal",
                ["sourceId"] = "cursor"
            });

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public void SourceBeatsHint_WhenHintPointsToTerminal()
    {
        // source=cursor 时必须以 Cursor 进程为准，hint 说 WindowsTerminal 也不算数。
        var cursor = new IntPtr(22);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA - Windows PowerShell", "powershell"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            new Dictionary<string, string>
            {
                ["workspacePath"] = WorkspacePath,
                ["windowHint"] = "WindowsTerminal",
                ["sourceId"] = "cursor"
            });

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public async Task ActivateAsync_CursorSource_ActivatesCursorWindow_NotTerminal()
    {
        IntPtr focused = IntPtr.Zero;
        var cursor = new IntPtr(22);

        var activator = new WorkspaceWindowActivator(
            () =>
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "powershell"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            hwnd =>
            {
                focused = hwnd;
                return true;
            });

        var ok = await activator.ActivateAsync(CursorPayload(), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(cursor, focused);
    }

    [Fact]
    public void NonEditorSource_StillRespectsFolderScoring()
    {
        // 非编辑器来源（例如自定义 source）维持既有打分语义，只是仍然排除终端。
        var notepad = new IntPtr(41);

        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "powershell"),
                new DesktopWindow(notepad, "ProjectA - 记事本", "notepad")
            ],
            new Dictionary<string, string> { ["workspacePath"] = WorkspacePath });

        Assert.Equal(notepad, hwnd);
    }

    [Fact]
    public void AntigravitySource_PrefersAntigravity_AndNeverATerminal()
    {
        var terminal = new IntPtr(11);
        var antigravity = new IntPtr(22);
        var payload = new Dictionary<string, string>
        {
            ["workspacePath"] = WorkspacePath,
            ["windowHint"] = "powershell",
            ["sourceId"] = "antigravity"
        };

        var matched = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(terminal, "ProjectA - Windows PowerShell", "powershell"),
                new DesktopWindow(antigravity, "index.ts - ProjectA - Antigravity", "Antigravity")
            ],
            payload);

        Assert.Equal(antigravity, matched);

        var fallback = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(terminal, "docs - ProjectA - powershell", "powershell"),
                new DesktopWindow(antigravity, "Welcome", "Antigravity")
            ],
            payload);

        Assert.Equal(antigravity, fallback);

        var none = WorkspaceWindowActivator.SelectWindow(
            [new DesktopWindow(terminal, "ProjectA", "powershell")],
            payload);
        Assert.Equal(IntPtr.Zero, none);
    }

    [Fact]
    public void CursorWorkspace_StillRejectsEveryTerminalProcess()
    {
        var cursor = new IntPtr(22);
        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "ProjectA", "WindowsTerminal"),
                new DesktopWindow(new IntPtr(12), "ProjectA", "pwsh"),
                new DesktopWindow(new IntPtr(13), "ProjectA", "powershell"),
                new DesktopWindow(new IntPtr(14), "ProjectA", "cmd"),
                new DesktopWindow(cursor, "index.ts - ProjectA - Cursor", "Cursor")
            ],
            CursorPayload(),
            "workspace");

        Assert.Equal(cursor, hwnd);
    }

    [Fact]
    public void TerminalRoute_ClaudeSource_MatchesWindowsTerminal()
    {
        var terminal = new IntPtr(77);
        var hwnd = WorkspaceWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "026-AgentCue", "notepad"),
                new DesktopWindow(terminal, "026-AgentCue - Windows Terminal", "WindowsTerminal")
            ],
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"D:\src\026-AgentCue",
                ["sourceId"] = "claude",
                ["routeType"] = "terminal"
            },
            "terminal");

        Assert.Equal(terminal, hwnd);
    }

    [Fact]
    public async Task TerminalRoute_ClaudeSource_FallsBackToMostRecentTerminal()
    {
        IntPtr focused = IntPtr.Zero;
        var recent = new IntPtr(77);
        var activator = new WorkspaceWindowActivator(
            () =>
            [
                new DesktopWindow(recent, "unrelated", "WindowsTerminal"),
                new DesktopWindow(new IntPtr(78), "also-unrelated", "pwsh"),
                new DesktopWindow(new IntPtr(79), "editor", "Cursor")
            ],
            hwnd =>
            {
                focused = hwnd;
                return true;
            });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"D:\src\NoSuchFolder",
                ["sourceId"] = "claude",
                ["routeType"] = "terminal"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(recent, focused);
    }
}
