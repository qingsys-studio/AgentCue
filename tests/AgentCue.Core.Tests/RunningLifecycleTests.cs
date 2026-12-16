using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// running 卡片的生命周期：同 SourceId + ContextKey 重置、终态原地翻转且路由不降级、
/// TTL 只清理过期 running。默认阈值是 10 分钟。全部使用内存存储和注入时钟。
/// </summary>
public class RunningLifecycleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsRunning_FollowsNormalizedKind()
    {
        var running = Event("r", AgentTaskKind.Running, Now, "terminal", "执行中");
        Assert.True(running.IsRunning);
        Assert.True(AgentTaskKind.IsRunning("RUNNING"));
        Assert.False(AgentTaskKind.IsRunning("completed"));
        Assert.False(AgentTaskKind.IsRunning(null));
    }

    [Fact]
    public async Task Running_ResetsSameSourceAndContext()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event("r1", AgentTaskKind.Running, Now.AddMinutes(-5), "workspace", "第一轮"));
        await engine.EnqueueEventAsync(Event("r2", AgentTaskKind.Running, Now, "terminal", "仍在执行"));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("r2", only.EventId);
        Assert.True(only.IsRunning);
        Assert.Equal("仍在执行", only.Title);
        Assert.Equal("workspace", only.RouteType);
    }

    [Fact]
    public async Task Completed_FlipsRunningInPlace_WithoutDowngradingRoute()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event(
            "r1",
            AgentTaskKind.Running,
            Now.AddMinutes(-12),
            "workspace",
            "执行中",
            new Dictionary<string, string> { ["windowHint"] = "Cursor" }));
        await engine.EnqueueEventAsync(Event(
            "c1",
            AgentTaskKind.Completed,
            Now,
            "terminal",
            "任务已完成",
            new Dictionary<string, string> { ["terminalPid"] = "42" }));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("c1", only.EventId);
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsRunning);
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
        Assert.False(only.RoutePayload.ContainsKey("terminalPid"));
    }

    [Fact]
    public async Task ActionRequired_FlipsRunning_AndMayUpgradeRoute()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event("r1", AgentTaskKind.Running, Now.AddMinutes(-2), "terminal", "执行中"));
        await engine.EnqueueEventAsync(Event(
            "a1",
            AgentTaskKind.ActionRequired,
            Now,
            "workspace",
            "等待批准",
            new Dictionary<string, string> { ["windowHint"] = "Cursor" }));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsActionRequired);
        Assert.Equal("workspace", only.RouteType);
        Assert.Equal("Cursor", only.RoutePayload["windowHint"]);
    }

    [Fact]
    public async Task Prune_RemovesOnlyStaleRunning()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event("stale", AgentTaskKind.Running, Now.AddMinutes(-31), "workspace", "僵尸"));
        await engine.EnqueueEventAsync(Event("fresh", AgentTaskKind.Running, Now.AddMinutes(-29), "workspace", "仍在跑", context: "other"));
        await engine.EnqueueEventAsync(Event("done", AgentTaskKind.Completed, Now.AddMinutes(-90), "workspace", "已完成", context: "done"));
        await engine.EnqueueEventAsync(Event("wait", AgentTaskKind.ActionRequired, Now.AddHours(-2), "workspace", "等待", context: "wait"));

        await engine.PruneStaleRunning(TimeSpan.FromMinutes(30));

        var ids = engine.GetSnapshot().Select(item => item.EventId).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(["done", "fresh", "wait"], ids);
    }

    [Fact]
    public async Task Prune_KeepsRunningAtExactTtlBoundary()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event("edge", AgentTaskKind.Running, Now.AddMinutes(-10), "workspace", "刚好 10 分钟"));

        await engine.PruneStaleRunning(TaskQueueEngine.DefaultRunningTtl);

        Assert.Equal("edge", Assert.Single(engine.GetSnapshot()).EventId);
    }

    [Fact]
    public async Task RunningReset_RefreshesTimestamp_SoTtlDoesNotFire()
    {
        var engine = Engine();
        await engine.EnqueueEventAsync(Event("r1", AgentTaskKind.Running, Now.AddMinutes(-40), "workspace", "旧心跳"));
        await engine.EnqueueEventAsync(Event("r2", AgentTaskKind.Running, Now.AddMinutes(-1), "workspace", "新心跳"));

        await engine.PruneStaleRunning(TimeSpan.FromMinutes(30));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("r2", only.EventId);
        Assert.True(only.IsRunning);
    }

    private static TaskQueueEngine Engine()
    {
        return new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000), () => Now);
    }

    private static AgentTaskEvent Event(
        string id,
        string kind,
        DateTimeOffset timestamp,
        string routeType,
        string title,
        Dictionary<string, string>? payload = null,
        string context = "ctx")
    {
        var state = kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed;
        return EventFactory.Create(
            id,
            "cursor",
            context,
            state,
            timestamp,
            title,
            routeType: routeType,
            routePayload: payload,
            kind: kind);
    }
}
