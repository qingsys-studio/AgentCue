using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

public class TaskQueueEngineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SameSourceAndContext_WithinThreeSeconds_KeepsOnlyLatestCompleted()
    {
        var store = new InMemoryQueueStore();
        var engine = new TaskQueueEngine(store, TimeSpan.FromMilliseconds(3000));
        var notifications = new List<int>();
        engine.QueueChanged += (_, args) =>
        {
            var snapshot = engine.GetSnapshot();
            Assert.Equal(args.Items.Count, snapshot.Count);
            notifications.Add(snapshot.Count);
        };

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "e1", "cursor", "chat-1", T0, "第一轮",
            routePayload: new Dictionary<string, string> { ["workspace"] = "old" }));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "e2", "cursor", "chat-1", T0.AddSeconds(1), "第二轮"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "e3", "cursor", "chat-1", T0.AddSeconds(2), "第三轮", "最新副标题",
            routePayload: new Dictionary<string, string>
            {
                ["workspace"] = "new",
                ["hwnd"] = "42"
            }));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("e3", only.EventId);
        Assert.Equal("cursor", only.SourceId);
        Assert.Equal("chat-1", only.ContextKey);
        Assert.Equal("第三轮", only.Title);
        Assert.Equal("最新副标题", only.Subtitle);
        Assert.Equal(AgentTaskState.Completed, only.State);
        Assert.Equal(T0.AddSeconds(2), only.Timestamp);
        Assert.Equal("new", only.RoutePayload["workspace"]);
        Assert.Equal("42", only.RoutePayload["hwnd"]);
        Assert.Equal(new[] { 1, 1, 1 }, notifications);
        Assert.Equal(3, store.SaveCount);
        Assert.Equal("e3", Assert.Single(store.Items).EventId);
    }

    [Fact]
    public async Task DifferentContextKeys_WithinThreeSeconds_KeepIndependentItems()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "e1", "cli", "task-a", T0, "任务 A"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "e2", "cli", "task-b", T0.AddMilliseconds(500), "任务 B"));

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.Equal("e1", items[0].EventId);
        Assert.Equal("task-a", items[0].ContextKey);
        Assert.Equal("任务 A", items[0].Title);
        Assert.Equal("e2", items[1].EventId);
        Assert.Equal("task-b", items[1].ContextKey);
        Assert.Equal("任务 B", items[1].Title);
    }

    [Fact]
    public async Task AfterDebounceWindow_NewTaskStays_AndDismissRemovesTarget()
    {
        var store = new InMemoryQueueStore();
        var engine = new TaskQueueEngine(store, TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "a", "cursor", "k1", T0, "第一项"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "b", "cursor", "k2", T0.AddSeconds(1), "第二项"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "a2", "cursor", "k1", T0.AddMilliseconds(3500), "超时后的新任务"));

        Assert.Equal(new[] { "a", "b", "a2" }, engine.GetSnapshot().Select(item => item.EventId).ToArray());

        await engine.DismissAsync("a2");
        Assert.Equal(new[] { "a", "b" }, engine.GetSnapshot().Select(item => item.EventId).ToArray());

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "a3", "cursor", "k1", T0.AddMilliseconds(4000), "出队后重新进入"));
        Assert.Equal(new[] { "a", "b", "a3" }, engine.GetSnapshot().Select(item => item.EventId).ToArray());

        var savesBeforeMissing = store.SaveCount;
        await engine.DismissAsync("missing");
        Assert.Equal(savesBeforeMissing, store.SaveCount);
        Assert.Equal(3, engine.GetSnapshot().Count);

        await engine.ClearAllAsync();
        Assert.Empty(engine.GetSnapshot());
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task DebounceRequiresSameSource_AndDoesNotMergeNonCompletedOrFreshBurst()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c1", "cursor", "same", T0, "来自 Cursor"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c2", "cli", "same", T0.AddSeconds(1), "来自 CLI"));
        Assert.Equal(new[] { "c1", "c2" }, engine.GetSnapshot().Select(item => item.EventId).ToArray());

        await engine.EnqueueEventAsync(EventFactory.Create(
            "r1", "cursor", "run", AgentTaskState.Running, T0, "运行中"));
        await engine.EnqueueEventAsync(EventFactory.Create(
            "r2", "cursor", "run", AgentTaskState.Running, T0.AddSeconds(1), "仍在运行"));
        Assert.Equal(2, engine.GetSnapshot().Count(item => item.State == AgentTaskState.Running));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "burst-1", "web", "burst", T0, "burst"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "burst-2", "web", "burst", T0.AddSeconds(2), "burst-2"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "burst-3", "web", "burst", T0.AddSeconds(4), "burst-3"));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "burst-4", "web", "burst", T0.AddSeconds(4).AddMilliseconds(3000), "burst-4"));

        var burst = engine.GetSnapshot().Where(item => item.ContextKey == "burst").Select(item => item.EventId).ToArray();
        Assert.Equal(new[] { "burst-3", "burst-4" }, burst);
    }
}
