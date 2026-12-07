using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class WorkspaceWindowActivatorTests
{
    [Fact]
    public async Task CursorHint_SelectsCursorWindow_AndSkipsExplorer()
    {
        var explorer = new IntPtr(11);
        var cursor = new IntPtr(22);
        IntPtr focused = IntPtr.Zero;
        var activator = new WorkspaceWindowActivator(
            () =>
            [
                new DesktopWindow(explorer, "026-AgentCue", "explorer"),
                new DesktopWindow(cursor, "App.xaml.cs - 026-AgentCue - Cursor", "Cursor")
            ],
            hwnd =>
            {
                focused = hwnd;
                return true;
            });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\01_Work\01_PersonalProjects\026-AgentCue",
                ["windowHint"] = "Cursor",
                ["sourceId"] = "cursor"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(cursor, focused);
    }

    [Fact]
    public async Task MultipleCursorWindows_MatchFolderName()
    {
        var agentCue = new IntPtr(31);
        var knowledge = new IntPtr(32);
        IntPtr focused = IntPtr.Zero;
        var activator = new WorkspaceWindowActivator(
            () =>
            [
                new DesktopWindow(agentCue, "App.xaml.cs - 026-AgentCue - Cursor", "Cursor"),
                new DesktopWindow(knowledge, "README.md - 024-KnowledgeBase - Cursor", "Cursor")
            ],
            hwnd =>
            {
                focused = hwnd;
                return true;
            });

        var ok = await activator.ActivateAsync(
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\work\024-KnowledgeBase",
                ["windowHint"] = "Cursor"
            },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(knowledge, focused);
    }
}
