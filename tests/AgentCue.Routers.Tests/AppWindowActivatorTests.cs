using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class AppWindowActivatorTests
{
    [Fact]
    public async Task ExcludesExplorer_AndPrefersBrowserProcess()
    {
        var explorer = new IntPtr(11);
        var chrome = new IntPtr(22);
        IntPtr focused = IntPtr.Zero;
        var activator = new AppWindowActivator(
            () =>
            [
                new DesktopWindow(explorer, "026-AgentCue", "explorer"),
                new DesktopWindow(chrome, "Gemini - Google Chrome", "chrome")
            ],
            hwnd =>
            {
                focused = hwnd;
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
        Assert.Equal(chrome, focused);
    }

    [Theory]
    [InlineData("msedge", "MicrosoftEdge", 31)]
    [InlineData("WorkBuddy", "WorkBuddy", 32)]
    [InlineData("DeepSeek", "DeepSeek", 33)]
    public void SelectWindow_MatchesAppHintProcess(string appHint, string processName, long expected)
    {
        var windows = new List<DesktopWindow>
        {
            new(new IntPtr(11), "AgentCue 说明", "explorer"),
            new(new IntPtr(31), "Gemini 对话", "msedge"),
            new(new IntPtr(32), "WorkBuddy 任务", "workbuddy"),
            new(new IntPtr(33), "DeepSeek 会话", processName)
        };

        var hwnd = AppWindowActivator.SelectWindow(
            windows,
            new Dictionary<string, string>
            {
                ["appHint"] = appHint,
                ["titleHint"] = "对话"
            });

        Assert.Equal(new IntPtr(expected), hwnd);
    }

    [Fact]
    public void SelectWindow_MatchesWorkBuddyProcessVariant()
    {
        var expected = new IntPtr(34);
        var hwnd = AppWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "026-AgentCue", "explorer"),
                new DesktopWindow(expected, "WorkBuddy", "WorkBuddy-app")
            ],
            new Dictionary<string, string> { ["appHint"] = "workbuddy" });

        Assert.Equal(expected, hwnd);
    }

    [Fact]
    public void SelectWindow_StillExcludesExplorerAndAgentCue_ForWorkBuddy()
    {
        var hwnd = AppWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(11), "WorkBuddy", "explorer"),
                new DesktopWindow(new IntPtr(12), "WorkBuddy", "AgentCue.App")
            ],
            new Dictionary<string, string> { ["appHint"] = "workbuddy" });

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public void SelectWindow_ReturnsZeroWhenOnlyExplorerMatches()
    {
        var hwnd = AppWindowActivator.SelectWindow(
            [new DesktopWindow(new IntPtr(11), "026-AgentCue", "explorer")],
            new Dictionary<string, string> { ["appHint"] = "chrome", ["titleHint"] = "026-AgentCue" });

        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Fact]
    public void SelectWindow_SkipsAgentCueItself()
    {
        var hwnd = AppWindowActivator.SelectWindow(
            [
                new DesktopWindow(new IntPtr(41), "AgentCue", "AgentCue.App"),
                new DesktopWindow(new IntPtr(42), "Claude 回复", "msedge")
            ],
            new Dictionary<string, string> { ["appHint"] = "msedge", ["titleHint"] = "Claude" });

        Assert.Equal(new IntPtr(42), hwnd);
    }

    [Fact]
    public void CanHandle_IsCaseInsensitive()
    {
        var activator = new AppWindowActivator(() => [], _ => false);
        Assert.True(activator.CanHandle("app-window"));
        Assert.True(activator.CanHandle("APP-WINDOW"));
        Assert.False(activator.CanHandle("workspace"));
    }
}
