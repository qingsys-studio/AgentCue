using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

public class RunningHeartbeatTitleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FallbackHeartbeat_KeepsRealTitle_AndRefreshesToolSubtitle()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "card-1",
            "cursor",
            @"E:\work\026-AgentCue",
            "026-AgentCue",
            "sess-1",
            AgentTaskState.Running,
            T0,
            "workspace",
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\work\026-AgentCue",
                [AgentTaskEvent.ConversationTitleKey] = "登录页改中文"
            },
            AgentTaskKind.Running));

        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "beat-1",
            "cursor",
            @"E:\work\026-AgentCue",
            "任务执行中",
            "工具调用: Read",
            AgentTaskState.Running,
            T0.AddSeconds(1),
            "workspace",
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\work\026-AgentCue",
                [AgentTaskEvent.TitleFallbackKey] = AgentTaskKind.Running,
                [AgentTaskEvent.ToolActionKey] = "工具调用: Read"
            },
            AgentTaskKind.Running));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("card-1", only.EventId);
        Assert.Equal("026-AgentCue", only.Title);
        Assert.Equal("工具调用: Read", only.Subtitle);
        Assert.Equal("登录页改中文", only.RoutePayload[AgentTaskEvent.ConversationTitleKey]);
        Assert.False(only.RoutePayload.ContainsKey(AgentTaskEvent.TitleFallbackKey));
        Assert.Equal(T0.AddSeconds(1), only.Timestamp);
    }
}
