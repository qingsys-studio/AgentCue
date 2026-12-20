using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// Cursor 钩子实测暴露的两类状态机缺陷的回归测试：
/// <list type="number">
///   <item><b>孪生 running</b>：<c>preToolUse</c> / <c>postToolUse</c> 成对爆发，
///         其中一条缺 <c>workspace_roots</c>，标题被窗口枚举兜底成无关窗口名
///         （实测 <c>Grok Build 3.33.38</c>），不能在入口另建一张卡。</item>
///   <item><b>completed 与后续 running 并存</b>：<c>stop</c> 先报 completed
///         （副标题是会话 UUID），同一工作区十几秒后继续执行再报 running
///         （副标题是 <c>工具调用: X</c>）。两者 ContextKey / workspacePath 相同，
///         但 Subtitle 不同，旧实现不会合并，导致顶部同时挂着"完成"与"执行中"。</item>
/// </list>
/// 全部使用内存存储与显式时间戳，不触碰真实用户目录。
/// </summary>
public class CursorHookStateMachineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 33, 32, TimeSpan.Zero);
    private const string Workspace = @"E:\01_Work\01_PersonalProjects\026-AgentCue";
    private const string SessionId = "8f3c1a2e-1111-4bbb-9ccc-000000000001";

    /// <summary>
    /// 场景 2：成对 burst 中缺 workspace 的那条不得分裂出孪生 running 卡。
    /// </summary>
    [Fact]
    public async Task WorkspaceLessBurst_DoesNotSpawnTwinRunningCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        // 第一条：带 workspace 的正常心跳，标题是工程名。
        await engine.EnqueueEventAsync(Running(
            "tool-a",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0,
            tool: "工具调用: Shell"));

        // 第二条：缺 workspace，标题被窗口兜底成无关窗口名（实测值）。
        await engine.EnqueueEventAsync(Running(
            "tool-b",
            contextKey: "cursor",
            title: "Grok Build 3.33.38",
            subtitle: "工具调用: Shell",
            timestamp: T0.AddMilliseconds(14),
            tool: "工具调用: Shell",
            workspacePath: null));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("tool-a", only.EventId);
        Assert.Equal("026-AgentCue", only.Title);
        Assert.True(only.IsRunning);
    }

    /// <summary>
    /// 场景 2 变体：缺 workspace 且没有 tool_name 的"裸心跳"同样不得建卡。
    /// 这类事件的 Title 与 conversationTitle 会被 <c>--emit</c> 写成同一个窗口兜底标题。
    /// </summary>
    [Fact]
    public async Task BareHeartbeatWithoutWorkspace_IsNotAddedAsNewCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Running(
            "tool-a",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0,
            tool: "工具调用: Shell"));

        await engine.EnqueueEventAsync(Running(
            "bare",
            contextKey: "cursor",
            title: "Grok Build 3.33.38",
            subtitle: null,
            timestamp: T0.AddMilliseconds(46),
            tool: null,
            workspacePath: null,
            conversationTitle: "Grok Build 3.33.38"));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("tool-a", only.EventId);
        Assert.Equal("026-AgentCue", only.Title);
    }

    /// <summary>
    /// 场景 1：completed 之后同一工作区重新 running，不得与旧"完成"卡并存。
    /// 实现上是把旧卡<b>原地翻转</b>回 running（保留 EventId 与路由），
    /// 这样点击跳转的目标与卡片位置都不会跳变。
    /// </summary>
    [Fact]
    public async Task RunningAfterCompleted_SameWorkspace_RemovesStaleCompletedCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        // stop 钩子：completed，副标题是会话 UUID。
        await engine.EnqueueEventAsync(Event(
            "done",
            AgentTaskKind.Completed,
            Workspace,
            "026-AgentCue",
            SessionId,
            T0,
            workspacePath: Workspace));

        Assert.Single(engine.GetSnapshot());

        // 14 秒后同一工作区继续执行：running，副标题是工具动作。
        await engine.EnqueueEventAsync(Running(
            "resume",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0.AddSeconds(14),
            tool: "工具调用: Shell"));

        // 关键断言：只剩一张卡，且它已不是"完成"状态。
        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsRunning);
        Assert.Equal(AgentTaskKind.Running, only.Kind);
        Assert.Equal("工具调用: Shell", only.Subtitle);
        Assert.Equal("026-AgentCue", only.Title);
    }

    /// <summary>
    /// 场景 1 变体：会话 ID 相同（副标题一致）时，同一件事只能留一张卡。
    /// 既有卡片会被原地翻转成 running，而不是并存，也不一定换 EventId。
    /// </summary>
    [Fact]
    public async Task RunningAfterCompleted_SameSession_DoesNotKeepBothCards()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Event(
            "done",
            AgentTaskKind.Completed,
            Workspace,
            "026-AgentCue",
            SessionId,
            T0,
            workspacePath: null));

        await engine.EnqueueEventAsync(Running(
            "resume",
            contextKey: SessionId,
            title: "026-AgentCue",
            subtitle: SessionId,
            timestamp: T0.AddSeconds(14),
            tool: null,
            workspacePath: null));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsRunning);
        Assert.Equal(AgentTaskKind.Running, only.Kind);
        Assert.Equal(SessionId, only.Subtitle);
    }

    /// <summary>
    /// 反向保护：同一工作区里的<b>并行会话</b>（对话标题不同）不能被误删。
    /// 这是场景 1 修复最容易踩到的副作用，必须守住。
    /// </summary>
    [Fact]
    public async Task ParallelConversations_SameWorkspace_KeepTheirOwnCards()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        // 会话 A 已完成。
        await engine.EnqueueEventAsync(Event(
            "done-a",
            AgentTaskKind.Completed,
            Workspace,
            "026-AgentCue",
            SessionId,
            T0,
            workspacePath: Workspace,
            conversationTitle: "会话 A 的提示词"));

        // 会话 B 在同一工作区里继续执行。
        await engine.EnqueueEventAsync(Running(
            "run-b",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0.AddSeconds(14),
            tool: "工具调用: Shell",
            conversationTitle: "会话 B 的提示词"));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Contains(snapshot, item => item.EventId == "done-a");
        Assert.Contains(snapshot, item => item.EventId == "run-b");
    }

    /// <summary>
    /// 反向保护：不同工作区的 running 不应清掉别的工程已完成的卡片。
    /// </summary>
    [Fact]
    public async Task RunningInOtherWorkspace_KeepsUnrelatedCompletedCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Event(
            "done-a",
            AgentTaskKind.Completed,
            Workspace,
            "026-AgentCue",
            SessionId,
            T0,
            workspacePath: Workspace,
            conversationTitle: "会话 A 的提示词"));

        await engine.EnqueueEventAsync(Running(
            "run-b",
            @"E:\work\another-project",
            "another-project",
            "工具调用: Shell",
            T0.AddSeconds(14),
            tool: "工具调用: Shell",
            conversationTitle: "另一个工程的提示词"));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, snapshot.Count);
    }

    /// <summary>
    /// 倒序场景（日志实证）：无 workspace 的裸心跳<b>先</b>到达，3 秒后带 workspace 的真任务才到。
    /// 裸卡先上岛时队列是空的，正向拦截无从生效；真任务到达后必须把它吞并，不能并存。
    /// </summary>
    [Fact]
    public async Task WorkspaceLessBareHeartbeatArrivingFirst_IsAbsorbedByLaterRealTask()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        // 10:33:43 无 workspace 裸心跳：标题被窗口兜底成无关窗口名，Title 与 conversationTitle 相同。
        await engine.EnqueueEventAsync(Running(
            "bare",
            contextKey: "cursor",
            title: "Grok Build 3.33.38",
            subtitle: null,
            timestamp: T0,
            tool: null,
            workspacePath: null,
            conversationTitle: "Grok Build 3.33.38"));

        // 队列为空时正向拦截不生效，裸卡先上岛（这是被记录的真实行为）。
        Assert.Single(engine.GetSnapshot());

        // 10:33:46 带 workspace 的真任务到达。
        await engine.EnqueueEventAsync(Running(
            "real",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0.AddSeconds(3),
            tool: "工具调用: Shell"));

        // 真任务把裸卡吞并，最终只剩它自己。
        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("real", only.EventId);
        Assert.Equal("026-AgentCue", only.Title);
        Assert.True(only.IsRunning);
    }

    /// <summary>
    /// 反向保护：裸卡若携带真实用户提示词（不是窗口兜底标题），即便没有 workspace
    /// 也不该被后来的真任务吞掉——那可能是同一窗口里的另一段对话。
    /// </summary>
    [Fact]
    public async Task WorkspaceLessCardWithRealPrompt_IsNotAbsorbed()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Running(
            "prompted",
            contextKey: "cursor",
            title: "把登录页的错误提示改成中文",
            subtitle: null,
            timestamp: T0,
            tool: null,
            workspacePath: null,
            conversationTitle: "把登录页的错误"));

        await engine.EnqueueEventAsync(Running(
            "real",
            Workspace,
            "026-AgentCue",
            "工具调用: Shell",
            T0.AddSeconds(3),
            tool: "工具调用: Shell"));

        var snapshot = engine.GetSnapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Contains(snapshot, item => item.EventId == "prompted");
        Assert.Contains(snapshot, item => item.EventId == "real");
    }

    private static AgentTaskEvent Running(
        string id,
        string contextKey,
        string title,
        string? subtitle,
        DateTimeOffset timestamp,
        string? tool,
        string? workspacePath = Workspace,
        string? conversationTitle = null)
    {
        var payload = new Dictionary<string, string>();
        if (workspacePath is not null)
        {
            payload["workspacePath"] = workspacePath;
        }

        if (tool is not null)
        {
            payload[AgentTaskEvent.ToolActionKey] = tool;
        }

        if (conversationTitle is not null)
        {
            payload[AgentTaskEvent.ConversationTitleKey] = conversationTitle;
        }

        return new AgentTaskEvent(
            id,
            "cursor",
            contextKey,
            title,
            subtitle,
            AgentTaskState.Running,
            timestamp,
            "workspace",
            payload,
            AgentTaskKind.Running);
    }

    private static AgentTaskEvent Event(
        string id,
        string kind,
        string contextKey,
        string title,
        string? subtitle,
        DateTimeOffset timestamp,
        string? workspacePath = null,
        string? conversationTitle = null)
    {
        var payload = new Dictionary<string, string>();
        if (workspacePath is not null)
        {
            payload["workspacePath"] = workspacePath;
        }

        if (conversationTitle is not null)
        {
            payload[AgentTaskEvent.ConversationTitleKey] = conversationTitle;
        }

        var state = AgentTaskKind.IsRunning(kind) ? AgentTaskState.Running : AgentTaskState.Completed;
        return new AgentTaskEvent(
            id,
            "cursor",
            contextKey,
            title,
            subtitle,
            state,
            timestamp,
            "workspace",
            payload,
            kind);
    }
}
