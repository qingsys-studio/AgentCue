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
}
