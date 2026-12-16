using System.Diagnostics;
using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class SessionLocatorTests
{
    [Fact]
    public void UniquePrefix_SelectsThatNode()
    {
        var selected = 0;
        var nodes = new[]
        {
            new SessionNode("登录页改中文", "ListItem", select: () => selected++),
            new SessionNode("发布说明", "ListItem", select: () => selected += 10)
        };
        var request = new SessionFocusRequest(new IntPtr(7), "Cursor", "登录页改中文", "026-AgentCue");

        Assert.True(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(1, selected);
    }

    [Fact]
    public void DuplicatePrefix_DoesNotActivate()
    {
        var selected = 0;
        var nodes = new[]
        {
            new SessionNode("登录页改中文 A", "TabItem", select: () => selected++),
            new SessionNode("登录页改中文 B", "Button", select: () => selected++)
        };
        var request = new SessionFocusRequest(new IntPtr(7), "Antigravity", "登录页改中文", null);

        Assert.False(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(0, selected);
    }

    [Fact]
    public void MissingSelectionPattern_FallsThroughToInvoke()
    {
        var invoked = 0;
        var nodes = new[]
        {
            new SessionNode(
                "026-AgentCue",
                "TabItem",
                select: () => throw new InvalidOperationException("no selection"),
                invoke: () => invoked++)
        };
        var request = new SessionFocusRequest(new IntPtr(7), "WindowsTerminal", null, "026-AgentCue");

        Assert.True(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(1, invoked);
    }

    [Fact]
    public void ReadActiveTitle_ReturnsSelectedTab()
    {
        var nodes = new[]
        {
            new SessionNode("旧对话", "ListItem", isSelected: false),
            new SessionNode("当前对话", "TabItem", isSelected: true)
        };

        Assert.Equal("当前对话", SessionLocator.ReadActiveTitle(nodes));
    }

    [Fact]
    public async Task Timeout_AbortsBeforeSelection()
    {
        var selected = 0;
        var navigator = new SessionNavigator((hwnd, token) =>
        {
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
            token.ThrowIfCancellationRequested();
            return
            [
                new SessionNode("026-AgentCue", "TabItem", select: () => selected++)
            ];
        }, TimeSpan.FromMilliseconds(40));

        var request = new SessionFocusRequest(new IntPtr(7), "WindowsTerminal", null, "026-AgentCue");
        var started = Stopwatch.StartNew();
        var opened = await navigator.TryOpenSessionAsync(request);
        started.Stop();
        await Task.Delay(60);

        Assert.False(opened);
        Assert.Equal(0, selected);
        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.FromMilliseconds(250), SessionNavigator.DefaultTimeout);
    }

    [Fact]
    public void TryGetActiveSessionTitle_ReadsSelectedNode()
    {
        var navigator = new SessionNavigator((_, _) =>
        [
            new SessionNode("当前对话", "TabItem", isSelected: true)
        ]);

        Assert.Equal("当前对话", navigator.TryGetActiveSessionTitle(new IntPtr(11)));
        Assert.Null(navigator.TryGetActiveSessionTitle(IntPtr.Zero));
    }
}
