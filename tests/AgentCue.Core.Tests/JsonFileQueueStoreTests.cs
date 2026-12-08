using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

public class JsonFileQueueStoreTests
{
    [Fact]
    public async Task AtomicWrite_ThenNewStore_RestoresEveryFieldAndRoutePayload()
    {
        Assert.Equal(AppPaths.Current.QueueSnapshotPath, new JsonFileQueueStore().FilePath);
        Assert.Equal("data/queue.snapshot.json", JsonFileQueueStore.DefaultRelativePath);

        using var temp = new TempWorkspace();
        var path = temp.GetPath("data/queue.snapshot.json");
        var originalPayload = new Dictionary<string, string>
        {
            ["workspace"] = "E:\\work\\agent",
            ["hwnd"] = "0x1A2B",
            ["url"] = "https://chatgpt.com/c/abc"
        };
        var events = new[]
        {
            EventFactory.Create(
                "evt-completed",
                "cursor",
                "ctx-workspace",
                AgentTaskState.Completed,
                new DateTimeOffset(2026, 12, 6, 9, 30, 15, 123, TimeSpan.FromHours(8)),
                "整理队列快照",
                "含路由参数",
                "workspace",
                new Dictionary<string, string>(originalPayload)),
            EventFactory.Create(
                "evt-failed",
                "cli",
                "ctx-cli",
                AgentTaskState.Failed,
                new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.Zero),
                "命令失败",
                null,
                "hwnd",
                new Dictionary<string, string> { ["hwnd"] = "100" }),
            EventFactory.Create(
                "evt-running",
                "web",
                "ctx-web",
                AgentTaskState.Running,
                new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(-5)),
                "页面仍在生成",
                "deepseek",
                "cdp",
                new Dictionary<string, string>
                {
                    ["port"] = "9222",
                    ["targetId"] = "ABC123"
                })
        };

        var store = new JsonFileQueueStore(path);
        await store.SaveAsync(new[] { events[0] }, CancellationToken.None);
        await store.SaveAsync(events, CancellationToken.None);

        originalPayload["workspace"] = "mutated-after-save";

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));

        var reloaded = await new JsonFileQueueStore(path).LoadAsync(CancellationToken.None);
        Assert.Equal(events.Length, reloaded.Count);
        for (var i = 0; i < events.Length; i++)
        {
            AssertSameEvent(events[i], reloaded[i]);
        }

        Assert.Equal(@"E:\work\agent", reloaded[0].RoutePayload["workspace"]);

        var engine = new TaskQueueEngine(new JsonFileQueueStore(path));
        await engine.InitializeAsync();
        var restored = engine.GetSnapshot();
        Assert.Equal(events.Length, restored.Count);
        for (var i = 0; i < events.Length; i++)
        {
            AssertSameEvent(events[i], restored[i]);
        }
    }

    private static void AssertSameEvent(AgentTaskEvent expected, AgentTaskEvent actual)
    {
        Assert.Equal(expected.EventId, actual.EventId);
        Assert.Equal(expected.SourceId, actual.SourceId);
        Assert.Equal(expected.ContextKey, actual.ContextKey);
        Assert.Equal(expected.Title, actual.Title);
        Assert.Equal(expected.Subtitle, actual.Subtitle);
        Assert.Equal(expected.State, actual.State);
        Assert.Equal(expected.Timestamp, actual.Timestamp);
        Assert.Equal(expected.RouteType, actual.RouteType);
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal(
            expected.RoutePayload.OrderBy(pair => pair.Key),
            actual.RoutePayload.OrderBy(pair => pair.Key));
    }
}
