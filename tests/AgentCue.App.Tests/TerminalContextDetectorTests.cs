using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class TerminalContextDetectorTests
{
    [Fact]
    public void KnownHostProcesses_CoverAllSupportedTerminals()
    {
        string[] expected =
        [
            "windowsterminal",
            "pwsh",
            "powershell",
            "cmd",
            "wezterm-gui",
            "alacritty",
            "mintty",
            "code",
            "cursor"
        ];

        foreach (var name in expected)
        {
            Assert.True(TerminalContextDetector.IsKnownHost(name), name + " 应被识别为终端宿主");
            Assert.True(TerminalContextDetector.IsKnownHost(name.ToUpperInvariant()), name + " 应大小写不敏感");
        }

        Assert.False(TerminalContextDetector.IsKnownHost("notepad"));
        Assert.False(TerminalContextDetector.IsKnownHost(""));
    }

    [Fact]
    public void BuildAncestorChain_WalksUpToMaxDepth()
    {
        // 构造一条长链：100 → 101 → ... → 130，全部非终端进程。
        static TerminalContextDetector.ParentProcessInfo? Lookup(uint pid)
        {
            return pid >= 130 ? null : new TerminalContextDetector.ParentProcessInfo(pid + 1, "node");
        }

        var chain = TerminalContextDetector.BuildAncestorChain(100, Lookup);

        Assert.Equal(TerminalContextDetector.MaxAncestorDepth, chain.Count);
        Assert.Equal(100, chain[0].ProcessId);
        Assert.All(chain, node => Assert.False(node.IsKnownHost));
    }

    [Fact]
    public void BuildAncestorChain_StopsOnCycle()
    {
        // 200 的父进程是 201，201 的父进程又是 200：必须能自终止。
        static TerminalContextDetector.ParentProcessInfo? Lookup(uint pid)
        {
            return pid switch
            {
                200 => new TerminalContextDetector.ParentProcessInfo(201, "a"),
                201 => new TerminalContextDetector.ParentProcessInfo(200, "b"),
                _ => null
            };
        }

        var chain = TerminalContextDetector.BuildAncestorChain(200, Lookup);

        Assert.Equal(2, chain.Count);
    }

    [Fact]
    public void BuildAncestorChain_MarksTerminalHostAncestor()
    {
        static TerminalContextDetector.ParentProcessInfo? Lookup(uint pid)
        {
            return pid switch
            {
                1000 => new TerminalContextDetector.ParentProcessInfo(2000, "node.exe"),
                2000 => new TerminalContextDetector.ParentProcessInfo(3000, "WindowsTerminal.exe"),
                3000 => new TerminalContextDetector.ParentProcessInfo(4000, "explorer.exe"),
                _ => null
            };
        }

        var chain = TerminalContextDetector.BuildAncestorChain(1000, Lookup);

        Assert.Equal(3, chain.Count);
        Assert.False(chain[0].IsKnownHost);
        Assert.Equal("node", chain[0].Name);
        Assert.True(chain[1].IsKnownHost);
        Assert.Equal("WindowsTerminal", chain[1].Name);
        // explorer 永不被视作终端宿主。
        Assert.False(chain[2].IsKnownHost);
    }

    [Fact]
    public void MatchAncestors_CapturesSoleVisibleWindowAsPreciseHwnd()
    {
        var ancestors = new List<TerminalContextDetector.ProcessNode>
        {
            new(1000, "pwsh", true)
        };
        var windows = new List<TerminalContextDetector.TerminalWindowInfo>
        {
            new(new IntPtr(555), "PowerShell", 1000, "pwsh")
        };

        var context = TerminalContextDetector.MatchAncestors(ancestors, windows, @"E:\work\ProjectB");

        Assert.Equal(new IntPtr(555), context.TerminalHwnd);
        Assert.Equal(1000, context.TerminalPid);
        Assert.Equal("pwsh", context.TerminalProcess);
        Assert.Equal(@"E:\work\ProjectB", context.WorkspacePath);
        Assert.True(context.HasPreciseWindow);
    }

    [Fact]
    public void MatchAncestors_RecordsPidOnly_WhenTerminalOwnsMultipleWindows()
    {
        // 多开 Windows Terminal：同一 PID 下有 3 个可见窗口，无法在此确定是哪一个。
        var ancestors = new List<TerminalContextDetector.ProcessNode>
        {
            new(9001, "WindowsTerminal", true)
        };
        var windows = new List<TerminalContextDetector.TerminalWindowInfo>
        {
            new(new IntPtr(101), "ProjectA - claude", 9001, "WindowsTerminal"),
            new(new IntPtr(102), "ProjectB - opencode", 9001, "WindowsTerminal"),
            new(new IntPtr(103), "PowerShell", 9001, "WindowsTerminal")
        };

        var context = TerminalContextDetector.MatchAncestors(ancestors, windows, @"E:\work\ProjectB");

        Assert.Equal(IntPtr.Zero, context.TerminalHwnd);
        Assert.False(context.HasPreciseWindow);
        Assert.Equal(9001, context.TerminalPid);
        Assert.Equal("WindowsTerminal", context.TerminalProcess);
        Assert.True(context.HasProcessHint);
    }

    [Fact]
    public void MatchAncestors_IgnoresExplorerAndAgentCueWindows()
    {
        var ancestors = new List<TerminalContextDetector.ProcessNode>
        {
            new(7000, "explorer", true)
        };
        var windows = new List<TerminalContextDetector.TerminalWindowInfo>
        {
            new(new IntPtr(601), "026-AgentCue", 7000, "explorer")
        };

        var context = TerminalContextDetector.MatchAncestors(ancestors, windows, null);

        // explorer 不算终端宿主（不在已知列表），因此什么也不该记录。
        Assert.Equal(IntPtr.Zero, context.TerminalHwnd);
        Assert.Null(context.TerminalPid);
    }

    [Fact]
    public void MatchAncestors_ReturnsEmptyContextWhenNoHostInChain()
    {
        var ancestors = new List<TerminalContextDetector.ProcessNode>
        {
            new(1000, "node", false),
            new(2000, "git", false)
        };

        var context = TerminalContextDetector.MatchAncestors(ancestors, [], @"E:\work\x");

        Assert.Equal(IntPtr.Zero, context.TerminalHwnd);
        Assert.Null(context.TerminalPid);
        Assert.Null(context.TerminalProcess);
        Assert.Equal(@"E:\work\x", context.WorkspacePath);
    }

    [Fact]
    public void MatchAncestors_PicksClosestHostInChain()
    {
        // 同时有 pwsh 与 WindowsTerminal 祖先时，取更近的 pwsh（唯一窗口）。
        var ancestors = new List<TerminalContextDetector.ProcessNode>
        {
            new(1000, "pwsh", true),
            new(2000, "WindowsTerminal", true)
        };
        var windows = new List<TerminalContextDetector.TerminalWindowInfo>
        {
            new(new IntPtr(901), "PowerShell", 1000, "pwsh"),
            new(new IntPtr(902), "ProjectA - claude", 2000, "WindowsTerminal"),
            new(new IntPtr(903), "ProjectB - opencode", 2000, "WindowsTerminal")
        };

        var context = TerminalContextDetector.MatchAncestors(ancestors, windows, null);

        Assert.Equal(new IntPtr(901), context.TerminalHwnd);
        Assert.Equal(1000, context.TerminalPid);
    }

    [Fact]
    public void Detect_NeverThrows_EvenWhenWindowsEnumerationFails()
    {
        var context = TerminalContextDetector.Detect(
            () => throw new InvalidOperationException("boom"),
            currentDirectory: null,
            selfProcessId: Environment.ProcessId);

        Assert.NotNull(context);
        Assert.NotNull(context.AncestorChain);
    }

    [Fact]
    public void Detect_UsesInjectedCurrentDirectoryAsWorkspace()
    {
        var context = TerminalContextDetector.Detect(
            () => [],
            currentDirectory: @"E:\work\ProjectB",
            selfProcessId: Environment.ProcessId);

        Assert.Equal(@"E:\work\ProjectB", context.WorkspacePath);
    }

    [Fact]
    public void NormalizeProcessName_StripsPathAndExtension()
    {
        Assert.Equal("pwsh", TerminalContextDetector.NormalizeProcessName(@"C:\Program Files\PowerShell\7\pwsh.exe"));
        Assert.Equal("WindowsTerminal", TerminalContextDetector.NormalizeProcessName("WindowsTerminal.EXE"));
        Assert.Equal("cmd", TerminalContextDetector.NormalizeProcessName("cmd"));
        Assert.Equal(string.Empty, TerminalContextDetector.NormalizeProcessName(null));
    }
}
