using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 等待决定的卡片在后续 running / completed 到达时按宿主句柄原地翻转。
/// </summary>
public class ActionRequiredAnchorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RunningWithoutSession_SameHost_FlipsInPlace()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Waiting("card-1", conversationTitle: null));
        await engine.EnqueueEventAsync(FollowUp("card-2", AgentTaskKind.Running, AgentTaskState.Running, "正在执行", conversationTitle: null));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("card-1", only.EventId);
        Assert.Equal(AgentTaskKind.Running, only.NormalizedKind);
        Assert.Equal("正在执行", only.Title);
        Assert.Equal("88001", only.RoutePayload[AgentTaskEvent.HostHwndKey]);
        Assert.Equal(0, IndexOf(engine, "card-1"));
    }

    [Fact]
    public async Task CompletedWithoutSession_SameHost_FlipsWithoutAppending()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Waiting("card-1", conversationTitle: "登录页改中文"));
        await engine.EnqueueEventAsync(FollowUp(
            "card-2",
            AgentTaskKind.Completed,
            AgentTaskState.Completed,
            "已经改完",
            conversationTitle: "登录页改中文"));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("card-1", only.EventId);
        Assert.Equal(AgentTaskKind.Completed, only.NormalizedKind);
        Assert.Equal("已经改完", only.Title);
        Assert.Equal(AgentTaskState.Completed, only.State);
    }

    [Fact]
    public async Task ConflictingConversationTitle_StaysASeparateCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Waiting("card-1", conversationTitle: "登录页改中文"));
        await engine.EnqueueEventAsync(FollowUp(
            "card-2",
            AgentTaskKind.Running,
            AgentTaskState.Running,
            "另一段",
            conversationTitle: "写一份发布说明"));

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.Equal("card-1", items[0].EventId);
        Assert.Equal(AgentTaskKind.ActionRequired, items[0].NormalizedKind);
        Assert.Equal(AgentTaskKind.Running, items[1].NormalizedKind);
    }

    private static int IndexOf(TaskQueueEngine engine, string eventId)
    {
        var items = engine.GetSnapshot();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].EventId == eventId)
            {
                return i;
            }
        }

        return -1;
    }

    private static AgentTaskEvent Waiting(string eventId, string? conversationTitle)
    {
        return EventFactory.Create(
            eventId,
            "cursor",
            "workspace-a",
            AgentTaskState.Completed,
            T0,
            "等待决定",
            subtitle: null,
            routePayload: Payload(conversationTitle),
            kind: AgentTaskKind.ActionRequired);
    }

    private static AgentTaskEvent FollowUp(
        string eventId,
        string kind,
        AgentTaskState state,
        string title,
        string? conversationTitle)
    {
        return EventFactory.Create(
            eventId,
            "claude",
            "different-context",
            state,
            T0.AddSeconds(2),
            title,
            subtitle: null,
            routeType: "terminal",
            routePayload: Payload(conversationTitle),
            kind: kind);
    }

    private static Dictionary<string, string> Payload(string? conversationTitle)
    {
        var payload = new Dictionary<string, string>
        {
            [AgentTaskEvent.HostHwndKey] = "88001",
            ["workspacePath"] = @"E:\work\026-AgentCue"
        };
        if (!string.IsNullOrWhiteSpace(conversationTitle))
        {
            payload[AgentTaskEvent.ConversationTitleKey] = conversationTitle;
        }

        return payload;
    }

    [Fact]
    public async Task SingleAnchorlessToast_HttpCompleted_FlipsInPlace()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Toast("toast-card", "toast:101", T0));
        await engine.EnqueueEventAsync(HttpCompleted("http-card", T0.AddSeconds(5)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("toast-card", only.EventId);
        Assert.Equal(AgentTaskKind.Completed, only.NormalizedKind);
        Assert.Equal(AgentTaskState.Completed, only.State);
        Assert.Equal("011-video-editing-workflow", only.Title);
        Assert.Equal("toast:101", only.ContextKey);
    }

    [Fact]
    public async Task TwoAnchorlessToasts_AreNotMerged()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Toast("toast-a", "toast:101", T0));
        await engine.EnqueueEventAsync(Toast("toast-b", "toast:202", T0.AddSeconds(1), "Pick a different folder"));
        await engine.EnqueueEventAsync(HttpCompleted("http-card", T0.AddSeconds(5)));

        var items = engine.GetSnapshot();
        Assert.Equal(3, items.Count);
        Assert.Equal(AgentTaskKind.ActionRequired, items[0].NormalizedKind);
        Assert.Equal(AgentTaskKind.ActionRequired, items[1].NormalizedKind);
        Assert.Equal(AgentTaskKind.Completed, items[2].NormalizedKind);
    }

    [Fact]
    public async Task ToastResume_FlipsActionRequiredToRunning()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Toast("toast-card", "toast:101", T0));
        await engine.EnqueueEventAsync(Resume("resume", "toast:101", T0.AddSeconds(2)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("toast-card", only.EventId);
        Assert.Equal(AgentTaskKind.Running, only.NormalizedKind);
        Assert.Equal(AgentTaskState.Running, only.State);
        Assert.Equal("已确认，继续执行中", only.Subtitle);
        Assert.Equal("Requesting your permission", only.Title);
    }

    [Fact]
    public async Task ToastResume_DoesNotRevertCompletedCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Toast("toast-card", "toast:101", T0));
        await engine.EnqueueEventAsync(HttpCompleted("http-card", T0.AddSeconds(3)));
        await engine.EnqueueEventAsync(Resume("resume", "toast:101", T0.AddSeconds(4)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("toast-card", only.EventId);
        Assert.Equal(AgentTaskKind.Completed, only.NormalizedKind);
        Assert.Equal("011-video-editing-workflow", only.Title);
    }

    private static AgentTaskEvent Toast(string eventId, string contextKey, DateTimeOffset timestamp, string title = "Requesting your permission")
    {
        return EventFactory.Create(
            eventId,
            "antigravity",
            contextKey,
            AgentTaskState.Completed,
            timestamp,
            title,
            subtitle: "electron.app.Antigravity",
            routeType: "app-window",
            routePayload: new Dictionary<string, string>(),
            kind: AgentTaskKind.ActionRequired);
    }

    private static AgentTaskEvent HttpCompleted(string eventId, DateTimeOffset timestamp)
    {
        return EventFactory.Create(
            eventId,
            "antigravity",
            @"E:\work\011-video-editing-workflow",
            AgentTaskState.Completed,
            timestamp,
            "011-video-editing-workflow",
            routeType: "workspace",
            routePayload: new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\work\011-video-editing-workflow"
            },
            kind: AgentTaskKind.Completed);
    }

    private static AgentTaskEvent Resume(string eventId, string contextKey, DateTimeOffset timestamp)
    {
        return EventFactory.Create(
            eventId,
            "antigravity",
            contextKey,
            AgentTaskState.Running,
            timestamp,
            "Requesting your permission",
            subtitle: "已确认，继续执行中",
            routeType: "app-window",
            routePayload: new Dictionary<string, string> { ["toastResume"] = "1" },
            kind: AgentTaskKind.Running);
    }
}
