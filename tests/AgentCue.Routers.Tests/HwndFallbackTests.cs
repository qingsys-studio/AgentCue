using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class HwndFallbackTests
{
    private static readonly IntPtr DeadHwnd = new(999001);
    private static readonly IntPtr CursorHwnd = new(42);
    private static readonly IntPtr LiveHwnd = new(7);

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-42")]
    [InlineData("0x0")]
    [InlineData("0x0000")]
    public void TryParseHwnd_RejectsNonPositive(string text)
    {
        Assert.False(HwndWindowActivator.TryParseHwnd(text, out var hwnd));
        Assert.Equal(IntPtr.Zero, hwnd);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData(" 42 ", 42)]
    [InlineData("0x2A", 0x2A)]
    [InlineData("0X10", 0x10)]
    public void TryParseHwnd_AcceptsStrictlyPositive(string text, long expected)
    {
        Assert.True(HwndWindowActivator.TryParseHwnd(text, out var hwnd));
        Assert.Equal(new IntPtr(expected), hwnd);
    }

    [Fact]
    public async Task DestroyedHwnd_FallsBackToCursorHostBySourceId()
    {
        var activated = new List<IntPtr>();
        var activator = new HwndWindowActivator(
            _ => false,
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            () =>
            [
                new DesktopWindow(new IntPtr(9), "Notepad", "notepad"),
                new DesktopWindow(CursorHwnd, "sample-repo - Cursor", "Cursor", 100)
            ]);

        var ok = await activator.ActivateAsync(Payload("999001", "cursor", workspace: null), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal([CursorHwnd], activated);
    }

    [Fact]
    public async Task InvalidHwnd_FallsBackToCursorHost()
    {
        var activated = new List<IntPtr>();
        var activator = new HwndWindowActivator(
            _ => false,
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            () => [new DesktopWindow(CursorHwnd, "Cursor", "Cursor")]);

        var ok = await activator.ActivateAsync(Payload("0", "cursor", workspace: null), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(CursorHwnd, Assert.Single(activated));
    }

    [Fact]
    public async Task DestroyedHwnd_WithoutAnyHostWindow_ReturnsFalse()
    {
        var activated = new List<IntPtr>();
        var activator = new HwndWindowActivator(
            _ => false,
            hwnd =>
            {
                activated.Add(hwnd);
                return true;
            },
            () => [new DesktopWindow(new IntPtr(9), "Notepad", "notepad")]);

        var ok = await activator.ActivateAsync(Payload("999001", "cursor", workspace: null), CancellationToken.None);

        Assert.False(ok);
        Assert.Empty(activated);
    }

    [Fact]
    public async Task LiveHwnd_DoesNotFallBack()
    {
        var activated = new List<IntPtr>();
        var activator = new HwndWindowActivator(
            hwnd => hwnd == LiveHwnd,
            hwnd =>
            {
                activated.Add(hwnd);
                return false;
            },
            () => [new DesktopWindow(CursorHwnd, "Cursor", "Cursor")]);

        var ok = await activator.ActivateAsync(Payload("7", "cursor", workspace: "sample-repo"), CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(LiveHwnd, Assert.Single(activated));
    }

    [Fact]
    public void DeadPointer_IsNotReportedAsForegrounded()
    {
        Assert.False(Win32Native.IsWindowAlive(IntPtr.Zero));
        Assert.False(Win32Native.TryRestoreAndForeground(IntPtr.Zero));
        if (!Win32Native.IsWindowAlive(DeadHwnd))
        {
            Assert.False(Win32Native.TryRestoreAndForeground(DeadHwnd));
        }
    }

    private static Dictionary<string, string> Payload(string hwnd, string sourceId, string? workspace)
    {
        var payload = new Dictionary<string, string>
        {
            ["hwnd"] = hwnd,
            ["sourceId"] = sourceId
        };
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            payload["workspacePath"] = workspace;
        }

        return payload;
    }
}
