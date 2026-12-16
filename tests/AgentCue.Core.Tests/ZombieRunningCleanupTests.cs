using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 无工作区的窗口标题兜底 running 不能在任务结束后、重启后或长时间无心跳时继续挂在队列里。
/// 带有不同工作区路径的 running 不受这次清理影响。
/// </summary>
public class ZombieRunningCleanupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 11, 30, 0, TimeSpan.Zero);
    private const string Host = "4242";
    private const string Project = @"E:\work\026-AgentCue";
    private const string OtherProject = @"E:\work\011-video-editing-workflow";

    [Fact]
    public async Task Completed_SameWindow_DropsWorkspaceLessRunning()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Running(
            "project",
            Project,
            "026-AgentCue",
            Now.AddSeconds(-20),
            Project));
        await engine.EnqueueEventAsync(Running(
            "zombie",
            "Grok Build 3.33.38",
            "Grok Build 3.33.38",
            Now.AddSeconds(-5),
            workspace: null));

        await engine.EnqueueEventAsync(Done("done", Project, "026-AgentCue", Now));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("026-AgentCue", only.Title);
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsRunning);
    }

    [Fact]
    public async Task Completed_SameWindow_KeepsRunningThatHasAnotherWorkspace()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Running(
            "project",
            Project,
            "026-AgentCue",
            Now.AddSeconds(-20),
            Project));
        await engine.EnqueueEventAsync(Running(
            "other",
            OtherProject,
            "011-video-editing-workflow",
            Now.AddSeconds(-15),
            OtherProject));
        await engine.EnqueueEventAsync(Running(
            "zombie",
            "Grok Build 3.33.38",
            "Grok Build 3.33.38",
            Now.AddSeconds(-5),
            workspace: null));

        await engine.EnqueueEventAsync(Done("done", Project, "026-AgentCue", Now));

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.Title == "026-AgentCue" && item.Kind == AgentTaskKind.Completed);
        var other = Assert.Single(items, item => item.EventId == "other");
        Assert.True(other.IsRunning);
        Assert.Equal(OtherProject, other.RoutePayload["workspacePath"]);
    }

    [Fact]
    public async Task ColdStart_DropsPersistedRunning_KeepsCompletedAndActionRequired()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("data/queue.snapshot.json");
        var store = new JsonFileQueueStore(path);
        await store.SaveAsync(
            [
                Running("stale", "ctx-run", "仍在执行", Now.AddMinutes(-3), Project),
                Done("done", "ctx-done", "已经做完", Now.AddMinutes(-2)),
                EventFactory.Create(
                    "ask",
                    "cursor",
                    "ctx-ask",
                    AgentTaskState.Completed,
                    Now.AddMinutes(-1),
                    "等待确认",
                    routePayload: Payload(Project),
                    kind: AgentTaskKind.ActionRequired)
            ],
            CancellationToken.None);

        var engine = new TaskQueueEngine(store, TimeSpan.FromSeconds(3), () => Now);
        await engine.InitializeAsync();

        var restored = engine.GetSnapshot();
        Assert.Equal(2, restored.Count);
        Assert.Contains(restored, item => item.EventId == "done" && item.Kind == AgentTaskKind.Completed);
        Assert.Contains(restored, item => item.EventId == "ask" && item.IsActionRequired);
        Assert.DoesNotContain(restored, item => item.IsRunning);

        var onDisk = await store.LoadAsync(CancellationToken.None);
        Assert.Equal(2, onDisk.Count);
        Assert.DoesNotContain(onDisk, item => item.IsRunning);
    }

    [Fact]
    public async Task Running_ExpiresAfterTenMinutes_AndStaysWithinNine()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), TaskQueueEngine.DefaultRunningTtl);

        var engine = Engine();
        await engine.EnqueueEventAsync(Running(
            "expired",
            "ctx-expired",
            "超过 10 分钟",
            Now.AddMinutes(-10).AddSeconds(-1),
            Project));
        await engine.EnqueueEventAsync(Running(
            "fresh",
            "ctx-fresh",
            "9 分钟内",
            Now.AddMinutes(-9),
            Project));
        await engine.EnqueueEventAsync(Done("done", "ctx-done", "已完成", Now.AddHours(-2)));
        await engine.EnqueueEventAsync(EventFactory.Create(
            "ask",
            "cursor",
            "ctx-ask",
            AgentTaskState.Completed,
            Now.AddHours(-3),
            "等待确认",
            routePayload: Payload(Project),
            kind: AgentTaskKind.ActionRequired));

        await engine.PruneStaleRunning(TaskQueueEngine.DefaultRunningTtl);

        var ids = engine.GetSnapshot().Select(item => item.EventId).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(["ask", "done", "fresh"], ids);
    }

    private static TaskQueueEngine Engine()
    {
        return new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3), () => Now);
    }

    private static AgentTaskEvent Running(
        string id,
        string contextKey,
        string title,
        DateTimeOffset timestamp,
        string? workspace)
    {
        return EventFactory.Create(
            id,
            "cursor",
            contextKey,
            AgentTaskState.Running,
            timestamp,
            title,
            routeType: "workspace",
            routePayload: Payload(workspace),
            kind: AgentTaskKind.Running);
    }

    private static AgentTaskEvent Done(string id, string contextKey, string title, DateTimeOffset timestamp)
    {
        return EventFactory.Create(
            id,
            "cursor",
            contextKey,
            AgentTaskState.Completed,
            timestamp,
            title,
            routeType: "workspace",
            routePayload: Payload(Project),
            kind: AgentTaskKind.Completed);
    }

    private static Dictionary<string, string> Payload(string? workspace)
    {
        var payload = new Dictionary<string, string>
        {
            [AgentTaskEvent.HostHwndKey] = Host
        };
        if (workspace is not null)
        {
            payload["workspacePath"] = workspace;
        }

        return payload;
    }
}
