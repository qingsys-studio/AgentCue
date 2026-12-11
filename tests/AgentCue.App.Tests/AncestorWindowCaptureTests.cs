using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 父进程树回溯的纯逻辑：不调用真实 Toolhelp，也不碰用户目录。
/// </summary>
public class AncestorWindowCaptureTests
{
    [Fact]
    public void FindsWindowsTerminal_SkippingWindowlessAncestors()
    {
        var terminal = new IntPtr(88001);
        var chain = Chain(
            Node(1, 2, "agentcue", IntPtr.Zero, false),
            Node(2, 3, "claude", IntPtr.Zero, false),
            Node(3, 4, "pwsh", IntPtr.Zero, false),
            Node(4, 0, "WindowsTerminal", terminal, true));

        var hwnd = EmitCommandHandler.FindVisibleAncestorWindow(1, id => chain[id]);

        Assert.Equal(terminal, hwnd);
    }

    [Fact]
    public void ReturnsNull_WhenNoAncestorHasVisibleWindow()
    {
        var chain = Chain(
            Node(1, 2, "agentcue", IntPtr.Zero, false),
            Node(2, 3, "claude", IntPtr.Zero, false),
            Node(3, 4, "pwsh", IntPtr.Zero, false),
            Node(4, 0, "WindowsTerminal", IntPtr.Zero, false));

        Assert.Null(EmitCommandHandler.FindVisibleAncestorWindow(1, id => chain[id]));
    }

    [Fact]
    public void ReturnsNull_WhenParentChainCycles()
    {
        var chain = Chain(
            Node(1, 2, "agentcue", IntPtr.Zero, false),
            Node(2, 1, "claude", IntPtr.Zero, false));

        Assert.Null(EmitCommandHandler.FindVisibleAncestorWindow(1, id => chain[id]));
    }

    [Fact]
    public void StopsAfterEightLevels()
    {
        var nodes = new Dictionary<int, EmitCommandHandler.AncestorProcessNode>();
        for (var id = 1; id <= 9; id++)
        {
            var parent = id == 9 ? 0 : id + 1;
            var hwnd = id == 9 ? new IntPtr(99) : IntPtr.Zero;
            nodes[id] = Node(id, parent, "p" + id, hwnd, id == 9);
        }

        Assert.Null(EmitCommandHandler.FindVisibleAncestorWindow(1, id => nodes[id]));

        // 第 8 层（起始进程算第 1 层）上的窗口仍然命中。
        nodes[8] = Node(8, 9, "WindowsTerminal", new IntPtr(88), true);
        Assert.Equal(new IntPtr(88), EmitCommandHandler.FindVisibleAncestorWindow(1, id => nodes[id]));
    }

    private static Dictionary<int, EmitCommandHandler.AncestorProcessNode> Chain(
        params EmitCommandHandler.AncestorProcessNode[] nodes)
    {
        return nodes.ToDictionary(node => node.ProcessId);
    }

    private static EmitCommandHandler.AncestorProcessNode Node(
        int processId,
        int parentProcessId,
        string name,
        IntPtr hwnd,
        bool visible)
    {
        return new EmitCommandHandler.AncestorProcessNode(processId, parentProcessId, name, hwnd, visible);
    }
}
