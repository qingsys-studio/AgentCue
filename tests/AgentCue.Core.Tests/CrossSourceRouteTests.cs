using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 跨来源合并时不得降级路由。
/// <para>
/// 真实故障：同一个工作区的任务被 Cursor 的 stop 钩子（<c>--route workspace</c>）
/// 与 Claude Code 的 Stop 钩子（<c>--route terminal</c>）各上报一次，
/// 后者稳定晚 20-50ms 到达。上一版合并策略"用最新一条整条覆盖"，
/// 于是卡片最终携带 <c>terminal</c> 路由，点击时被终端路由接管，
/// 弹出的是 PowerShell 黑窗而不是 Cursor 窗口。
/// </para>
/// </summary>
public class CrossSourceRouteTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 36, 0, TimeSpan.Zero);

    private const string Session = "232e39d6-f14c-4e89-b36e-ae8ac71428db";
    private const string Workspace = @"E:\01_Work\01_PersonalProjects\007-family-growth-bank\FamilyCode";

    private static AgentTaskEvent CursorEvent(string id, DateTimeOffset at)
    {
        return new AgentTaskEvent(
            id,
            "cursor",
            Workspace,
            "FamilyCode",
            Session,
            AgentTaskState.Completed,
            at,
            "workspace",
            new Dictionary<string, string>
            {
                ["workspacePath"] = Workspace,
                ["windowHint"] = "Cursor",
                ["sourceId"] = "cursor"
            });
    }

    private static AgentTaskEvent ClaudeEvent(string id, DateTimeOffset at)
    {
        return new AgentTaskEvent(
            id,
            "claude",
            Workspace,
            "FamilyCode",
            Session,
            AgentTaskState.Completed,
            at,
            "terminal",
            new Dictionary<string, string>
            {
                ["workspacePath"] = Workspace,
                ["terminalPid"] = "9001",
                ["terminalProcess"] = "WindowsTerminal"
            });
    }

    [Fact]
    public async Task LateClaudeEvent_DoesNotDowngradeCursorWorkspaceRoute()
    {
        // 复现：cursor 先到（workspace），claude 晚 40ms（terminal）。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(CursorEvent("c1", T0));
        await engine.EnqueueEventAsync(ClaudeEvent("a1", T0.AddMilliseconds(40)));

        var only = Assert.Single(engine.GetSnapshot());

        // 关键断言：路由必须仍是 workspace，绝不能被后到的 terminal 顶掉。
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
        Assert.False(only.RoutePayload.ContainsKey("terminalPid"));
    }

    [Fact]
    public async Task LateClaudeEvent_StillRefreshesKind()
    {
        // 路由要保护，但语义（Kind）仍应跟随最新事件更新。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(CursorEvent("c1", T0));
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "a1",
            "claude",
            Workspace,
            "等待批准",
            Session,
            AgentTaskState.Completed,
            T0.AddMilliseconds(40),
            "terminal",
            new Dictionary<string, string> { ["terminalPid"] = "9001" },
            AgentTaskKind.ActionRequired));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsActionRequired);
        Assert.Equal("等待批准", only.Title);
        // 路由仍守住 workspace。
        Assert.Equal("workspace", only.RouteType);
    }

    [Fact]
    public async Task ClaudeAlone_KeepsTerminalRoute()
    {
        // 单源场景不受影响：只有 claude 上报时，terminal 路由必须原样保留。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(ClaudeEvent("a1", T0));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("terminal", only.RouteType);
        Assert.Equal("9001", only.RoutePayload["terminalPid"]);
    }

    [Fact]
    public async Task CursorAlone_KeepsWorkspaceRoute()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(CursorEvent("c1", T0));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
    }

    [Fact]
    public async Task LaterCursorEvent_UpgradesTerminalRouteToWorkspace()
    {
        // 反向：万一 terminal 先到（例如终端里跑 Claude 后又在 Cursor 里操作），
        // 后到的 cursor workspace 应当把路由升级为更精确的 workspace。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(ClaudeEvent("a1", T0));
        await engine.EnqueueEventAsync(CursorEvent("c1", T0.AddMilliseconds(40)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
    }

    [Fact]
    public async Task SameSourceLaterEvent_StillUpdatesRoute()
    {
        // 同来源的后续事件不受保护逻辑影响，路由照常更新。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "c1", "cursor", Workspace, "轮次1", Session, AgentTaskState.Completed,
            T0, "app-window",
            new Dictionary<string, string> { ["windowHint"] = "Cursor" }));
        await engine.EnqueueEventAsync(CursorEvent("c2", T0.AddSeconds(1)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("workspace", only.RouteType);
    }
}
