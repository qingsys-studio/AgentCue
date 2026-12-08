using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 同一任务的多源 / 多轮上报必须收敛成一张卡片。
/// <para>
/// 真实故障场景（运行期实测）：同一个 Claude Code 会话同时被 Cursor 的
/// <c>hooks.stop</c> 与 Claude Code 的 <c>hooks.Stop</c> 捕获（相隔约 28ms），
/// 一轮任务又触发了 4 次 Stop（间隔 3.3s，刚好擦过 3000ms 防抖窗口），
/// 最终在灵动岛里堆出 3 组 × 2 来源 = 6 条标题、UUID、时间戳几乎相同的卡片。
/// </para>
/// </summary>
public class TaskIdentityDedupTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 45, TimeSpan.Zero);

    /// <summary>与运行期实测一致的会话标识。</summary>
    private const string Session = "232e39d6-f14c-4e89-b36e-ae8ac71428db";

    private const string Workspace = @"E:\01_Work\01_PersonalProjects\007-family-growth-bank\FamilyCode";

    [Fact]
    public async Task TwoSources_SameSession_CollapseIntoOneCard()
    {
        // Cursor 的 stop 钩子与 Claude Code 的 Stop 钩子同时上报同一会话。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "cursor-1", "cursor", Workspace, T0, "FamilyCode", Session));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "claude-1", "claude", Workspace, T0.AddMilliseconds(28), "FamilyCode", Session));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("FamilyCode", only.Title);
        Assert.Equal(Session, only.Subtitle);
    }

    [Fact]
    public async Task MultipleTurns_OutsideDebounceWindow_CollapseIntoOneCard()
    {
        // 4 次 Stop，间隔 3.3s —— 每个间隔都大于 3000ms 防抖窗口，
        // 但它们是同一个会话的连续轮次，必须仍然只有一张卡。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        for (var turn = 0; turn < 4; turn++)
        {
            await engine.EnqueueEventAsync(EventFactory.Completed(
                "cursor-" + turn,
                "cursor",
                Workspace,
                T0.AddMilliseconds(3331 * turn),
                "FamilyCode",
                Session));
        }

        var only = Assert.Single(engine.GetSnapshot());
        // 内容跟随最新一轮。
        Assert.Equal("cursor-3", only.EventId);
        Assert.Equal(T0.AddMilliseconds(3331 * 3), only.Timestamp);
    }

    [Fact]
    public async Task RealWorldSixDuplicates_CollapseIntoOneCard()
    {
        // 完整复现运行期那 6 条：3 组 × 2 来源，间隔与实测一致。
        var offsets = new[] { 0, 3331, 3480 + 3331 };
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        var index = 0;
        foreach (var offset in offsets)
        {
            await engine.EnqueueEventAsync(EventFactory.Completed(
                "cursor-" + index++,
                "cursor",
                Workspace,
                T0.AddMilliseconds(offset),
                "FamilyCode",
                Session));
            await engine.EnqueueEventAsync(EventFactory.Completed(
                "claude-" + index++,
                "claude",
                Workspace,
                T0.AddMilliseconds(offset + 28),
                "FamilyCode",
                Session));
        }

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("FamilyCode", only.Title);
        Assert.Equal(Session, only.Subtitle);
    }

    [Fact]
    public async Task DuplicateCard_ShowsLatestSource()
    {
        // 用户选择：跨来源重复时显示"最新上报的那个来源"。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "cursor-1", "cursor", Workspace, T0, "FamilyCode", Session));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "claude-1", "claude", Workspace, T0.AddMilliseconds(28), "FamilyCode", Session));

        Assert.Equal("claude", Assert.Single(engine.GetSnapshot()).SourceId);
    }

    [Fact]
    public async Task LateStaleEvent_DoesNotOverwriteNewerCard()
    {
        // 迟到的旧事件（时间戳更早）不得把卡片内容倒退回旧状态。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "newer", "claude", Workspace, T0.AddSeconds(10), "最新标题", Session));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "older", "cursor", Workspace, T0, "过时标题", Session));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("newer", only.EventId);
        Assert.Equal("最新标题", only.Title);
        Assert.Equal("claude", only.SourceId);
    }

    [Fact]
    public async Task DifferentSessions_InSameWorkspace_StaySeparate()
    {
        // 关键边界：同一工作区里两个不同会话是两件任务，绝不能被并成一张。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "a", "cursor", Workspace, T0, "会话 A", "session-aaa"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "b", "cursor", Workspace, T0.AddSeconds(1), "会话 B", "session-bbb"));

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.Equal("session-aaa", items[0].Subtitle);
        Assert.Equal("session-bbb", items[1].Subtitle);
    }

    [Fact]
    public async Task SameSession_DifferentWorkspace_StaySeparate()
    {
        // 同一会话在别的项目目录里跑，属不同任务。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "a", "cursor", @"E:\proj\A", T0, "项目 A", Session));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "b", "cursor", @"E:\proj\B", T0.AddSeconds(1), "项目 B", Session));

        Assert.Equal(2, engine.GetSnapshot().Count);
    }

    [Fact]
    public async Task EventsWithoutSession_StillUseDebounceWindow()
    {
        // 浏览器 Toast 等没有 session 的事件：退回原有的"同源 + 防抖窗口"逻辑。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "t1", "web", "toast:1", T0, "Gemini", subtitle: null));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "t2", "web", "toast:1", T0.AddSeconds(1), "Gemini 更新", subtitle: null));

        // ContextKey 相同 → 同源防抖生效，合并为一张。
        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("t2", only.EventId);
    }

    [Fact]
    public async Task DifferentToastContexts_StaySeparate()
    {
        // 每条 Toast 的 ContextKey 都是 toast:<id>，彼此独立，不能被误并。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "t1", "web", "toast:1", T0, "Gemini", subtitle: null));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "t2", "web", "toast:2", T0.AddMilliseconds(100), "Gemini", subtitle: null));

        Assert.Equal(2, engine.GetSnapshot().Count);
    }

    [Fact]
    public async Task MergedCard_StillTracksKindFlip()
    {
        // 同一任务从 completed 翻转为 action-required 时仍要就地更新（不新增卡片）。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c1", "cursor", Workspace, T0, "FamilyCode", Session));
        await engine.EnqueueEventAsync(EventFactory.Create(
            "a1",
            "claude",
            Workspace,
            AgentTaskState.Completed,
            T0.AddMinutes(2),
            "等待批准",
            Session,
            kind: AgentTaskKind.ActionRequired));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("a1", only.EventId);
        Assert.True(only.IsActionRequired);
        Assert.Equal("claude", only.SourceId);
    }

    [Fact]
    public async Task AfterDismiss_NewTurnCreatesFreshCard()
    {
        // 用户点掉卡片后，同会话的下一轮完成应当重新出现（而不是永久吞掉）。
        var store = new InMemoryQueueStore();
        var engine = new TaskQueueEngine(store, TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "first", "cursor", Workspace, T0, "FamilyCode", Session));
        await engine.DismissAsync("first");
        Assert.Empty(engine.GetSnapshot());

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "second", "cursor", Workspace, T0.AddMinutes(5), "FamilyCode", Session));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("second", only.EventId);
    }

    [Fact]
    public async Task MergedCard_KeepsMorePreciseRoute()
    {
        // 合并后必须保留精度更高的路由：
        // workspace 能精准点到编辑器窗口，terminal 只会落到终端黑窗上。
        // 这里 cursor(workspace) 先到、claude(terminal) 后到，
        // 若让后到的覆盖，用户点击就会弹 PowerShell 而不是 Cursor。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "cursor-1", "cursor", Workspace, T0, "FamilyCode", Session,
            routeType: "workspace",
            routePayload: new Dictionary<string, string> { ["windowHint"] = "Cursor" }));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "claude-1", "claude", Workspace, T0.AddMilliseconds(28), "FamilyCode", Session,
            routeType: "terminal",
            routePayload: new Dictionary<string, string> { ["terminalPid"] = "9001" }));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
        Assert.False(only.RoutePayload.ContainsKey("terminalPid"));
    }
}
