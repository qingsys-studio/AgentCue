using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 同一扇窗口上连续的权限 toast 只留一张；running / completed 命中旧卡时清掉残留的等待确认。
/// </summary>
public class ToastPermissionQueueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 49, 21, TimeSpan.Zero);
    private const string Project = @"E:\work\011-video-editing-workflow";

    [Fact]
    public async Task RepeatedPermissionToasts_CollapseToLatestId()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Permission("toast:1", T0, "electron.app.Antigravity"));
        await engine.EnqueueEventAsync(Permission("toast:2", T0.AddSeconds(2), "second"));
        await engine.EnqueueEventAsync(Permission("toast:3", T0.AddSeconds(4), "third"));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.ActionRequired, only.NormalizedKind);
        Assert.Equal("toast:3", only.ContextKey);
        Assert.Equal("Requesting your permission:", only.Title);
        Assert.Equal("third", only.Subtitle);
        Assert.Equal(T0.AddSeconds(4), only.Timestamp);
    }

    [Fact]
    public async Task RunningHeartbeat_ClearsPermissionToast_ThenCompletedStaysOneCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(ProjectEvent(
            "run-1",
            AgentTaskKind.Running,
            AgentTaskState.Running,
            T0));
        await engine.EnqueueEventAsync(Permission("toast:48", T0.AddSeconds(20), "electron.app.Antigravity"));
        Assert.Equal(2, engine.GetSnapshot().Count);

        await engine.EnqueueEventAsync(ProjectEvent(
            "run-2",
            AgentTaskKind.Running,
            AgentTaskState.Running,
            new DateTimeOffset(2026, 12, 16, 10, 49, 48, TimeSpan.Zero)));

        var running = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Running, running.NormalizedKind);
        Assert.Equal("011-video-editing-workflow", running.Title);
        Assert.DoesNotContain(engine.GetSnapshot(), item => item.IsActionRequired);

        await engine.EnqueueEventAsync(ProjectEvent(
            "done",
            AgentTaskKind.Completed,
            AgentTaskState.Completed,
            new DateTimeOffset(2026, 12, 16, 10, 49, 55, TimeSpan.Zero)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Completed, only.NormalizedKind);
        Assert.False(only.IsRunning);
        Assert.False(only.IsActionRequired);
    }

    private static AgentTaskEvent Permission(string contextKey, DateTimeOffset timestamp, string subtitle)
    {
        return EventFactory.Create(
            contextKey,
            "antigravity",
            contextKey,
            AgentTaskState.Completed,
            timestamp,
            "Requesting your permission:",
            subtitle,
            "app-window",
            new Dictionary<string, string>(),
            AgentTaskKind.ActionRequired);
    }

    private static AgentTaskEvent ProjectEvent(
        string eventId,
        string kind,
        AgentTaskState state,
        DateTimeOffset timestamp)
    {
        return EventFactory.Create(
            eventId,
            "antigravity",
            Project,
            state,
            timestamp,
            "011-video-editing-workflow",
            subtitle: "011-video-editing-workflow",
            routeType: "workspace",
            routePayload: new Dictionary<string, string>
            {
                ["workspacePath"] = Project,
                [AgentTaskEvent.HostHwndKey] = "4242"
            },
            kind: kind);
    }
}
