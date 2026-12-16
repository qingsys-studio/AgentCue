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
        Assert.Equal(TimeSpan.FromMilliseconds(600), SessionNavigator.DefaultTimeout);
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

    [Fact]
    public void ContainsMatch_WhenPrefixMisses_SelectsTheOnlyNode()
    {
        var selected = 0;
        var nodes = new[]
        {
            new SessionNode("011-video-editing-workflow", "ListItem", select: () => selected++),
            new SessionNode("release-notes", "ListItem", select: () => selected += 10)
        };
        var request = new SessionFocusRequest(new IntPtr(7), "Antigravity", "video-editing", null);

        Assert.True(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(1, selected);
    }

    [Fact]
    public void ContainsMatch_FallsBackToWorkspace_WhenTitleMisses()
    {
        var selected = 0;
        var nodes = new[]
        {
            new SessionNode("011-video-editing-workflow", "TabItem", select: () => selected++),
            new SessionNode("release-notes", "ListItem", select: () => selected += 10)
        };
        var request = new SessionFocusRequest(
            new IntPtr(7),
            "cursor",
            "totally-unrelated-prompt",
            "011-video");

        Assert.True(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(1, selected);
    }

    [Fact]
    public void ContainsMatch_AmbiguousNames_DoNotActivate()
    {
        var selected = 0;
        var nodes = new[]
        {
            new SessionNode("011-video-editing-workflow", "ListItem", select: () => selected++),
            new SessionNode("notes-about-video-editing", "Button", select: () => selected++)
        };
        var request = new SessionFocusRequest(new IntPtr(7), "antigravity", "video-editing", "011-video");

        Assert.False(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(0, selected);
    }

    [Fact]
    public void DocumentDeeperThanEight_StillReachesTheListItem()
    {
        var selected = 0;
        SessionTreeNode node = new("011-video-editing-workflow", "ListItem", select: () => selected++);
        for (var i = 0; i < 10; i++)
        {
            node = new SessionTreeNode("group-" + i.ToString(), "Group", node);
        }

        var root = new SessionTreeNode("window", "Window", new SessionTreeNode("editor", "Document", node));
        var nodes = SessionTreeWalker.Collect(root, (item, _) => item.Visit(), CancellationToken.None);
        var request = new SessionFocusRequest(new IntPtr(7), "Antigravity", "011-video-editing-workflow", null);

        Assert.Contains(nodes, item => item.Name == "011-video-editing-workflow" && item.ControlType == "ListItem");
        Assert.True(SessionLocator.TryActivate(nodes, request));
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task SessionNav_LogsOutcomeAndTruncatedCandidates()
    {
        var lines = new List<string>();
        var matched = new SessionNavigator(
            (_, _) => [new SessionNode("011-video-editing-workflow", "ListItem", select: () => { })],
            log: lines.Add);
        var opened = await matched.TryOpenSessionAsync(
            new SessionFocusRequest(new IntPtr(12345), "antigravity", "011-video-editing-workflow", null));

        Assert.True(opened);
        var hit = Assert.Single(lines);
        Assert.Contains("[uia] session-nav", hit);
        Assert.Contains("proc=antigravity", hit);
        Assert.Contains("hwnd=12345", hit);
        Assert.Contains("query=\"011-video-editing-workflow\"", hit);
        Assert.Contains("nodes=1", hit);
        Assert.Contains("outcome=matched", hit);

        lines.Clear();
        var missed = new SessionNavigator(
            (_, _) =>
            [
                new SessionNode("very-long-candidate-title-that-should-truncate", "ListItem"),
                new SessionNode("another-session", "Button")
            ],
            log: lines.Add);
        var openedMiss = await missed.TryOpenSessionAsync(
            new SessionFocusRequest(new IntPtr(9), "antigravity", "011-video-editing-workflow", null));

        Assert.False(openedMiss);
        var miss = Assert.Single(lines);
        Assert.Contains("outcome=no-match", miss);
        Assert.Contains("candidates=\"very-long-candidate-titl | another-session\"", miss);
        Assert.DoesNotContain("title-that", miss);
    }

    private sealed class SessionTreeNode
    {
        private readonly Action? _select;

        public SessionTreeNode(string name, string controlType, Action? select = null)
            : this(name, controlType, select, [])
        {
        }

        public SessionTreeNode(string name, string controlType, params SessionTreeNode[] children)
            : this(name, controlType, null, children)
        {
        }

        private SessionTreeNode(string name, string controlType, Action? select, SessionTreeNode[] children)
        {
            Name = name;
            ControlType = controlType;
            _select = select;
            Children = children;
        }

        public string Name { get; }

        public string ControlType { get; }

        public SessionTreeNode[] Children { get; }

        public SessionVisit<SessionTreeNode> Visit()
        {
            var include = ControlType is "TabItem" or "ListItem" or "Button";
            var select = _select;
            return new SessionVisit<SessionTreeNode>(
                Name,
                ControlType,
                include,
                false,
                Children,
                select,
                null,
                null);
        }
    }
}
