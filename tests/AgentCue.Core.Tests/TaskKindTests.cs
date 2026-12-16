using System.Text.Json;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 事件语义类别（<c>kind</c>）的模型级测试：
/// 归一化、旧快照向后兼容、以及防抖窗口内跨类别合并。
/// 全部走临时目录 / 内存存储，不触碰真实用户目录。
/// </summary>
public class TaskKindTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Kind_DefaultsToCompleted()
    {
        // 不传 Kind 的老式构造（几乎所有既有调用点）必须仍然表示"已完成"。
        var evt = EventFactory.Completed("e1", "cursor", "ctx", T0, "完成");

        Assert.Equal(AgentTaskKind.Completed, evt.Kind);
        Assert.Equal(AgentTaskKind.Completed, evt.NormalizedKind);
        Assert.False(evt.IsActionRequired);
        Assert.False(evt.IsRunning);
    }

    [Fact]
    public void ActionRequiredEvent_IsDetected()
    {
        var evt = EventFactory.Create(
            "e1", "claude", "ctx", AgentTaskState.Completed, T0, "等待批准",
            kind: AgentTaskKind.ActionRequired);

        Assert.True(evt.IsActionRequired);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.NormalizedKind);
    }

    [Theory]
    [InlineData("running", "running")]
    [InlineData("RUNNING", "running")]
    [InlineData("Running", "running")]
    [InlineData("action-required", "action-required")]
    [InlineData("ACTION-REQUIRED", "action-required")]
    [InlineData("action_required", "action-required")]
    [InlineData("action required", "action-required")]
    [InlineData("actionrequired", "action-required")]
    [InlineData("completed", "completed")]
    [InlineData("Completed", "completed")]
    [InlineData("garbage", "completed")]
    [InlineData("", "completed")]
    [InlineData("   ", "completed")]
    [InlineData(null, "completed")]
    public void Normalize_AcceptsThreeSemanticValues(string? input, string expected)
    {
        Assert.Equal(expected, AgentTaskKind.Normalize(input));
    }

    [Fact]
    public async Task LegacySnapshotWithoutKind_FallsBackToCompleted()
    {
        // 模拟旧版本写出的 queue.snapshot.json：完全没有 Kind 字段。
        const string legacyJson = """
            [
              {
                "EventId": "legacy-1",
                "SourceId": "cursor",
                "ContextKey": "ctx-legacy",
                "Title": "旧版完成提醒",
                "Subtitle": null,
                "State": "Completed",
                "Timestamp": "2026-12-08T07:00:00+00:00",
                "RouteType": "workspace",
                "RoutePayload": { "workspacePath": "E:\\work\\legacy" }
              }
            ]
            """;

        using var workspace = new TempWorkspace();
        var path = workspace.GetPath("data/queue.snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, legacyJson);

        var store = new JsonFileQueueStore(path);
        var loaded = await store.LoadAsync(CancellationToken.None);

        var evt = Assert.Single(loaded);
        Assert.Equal(AgentTaskKind.Completed, evt.Kind);
        Assert.False(evt.IsActionRequired);
        Assert.Equal("旧版完成提醒", evt.Title);

        // 再写一次后，文件里才会出现 Kind，但值仍是合法的 completed。
        await store.SaveAsync(loaded, CancellationToken.None);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var kind = document.RootElement[0].GetProperty("Kind").GetString();
        Assert.Equal(AgentTaskKind.Completed, kind);
    }

    [Fact]
    public async Task Snapshot_WithUnknownKind_IsNormalizedOnLoad()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.GetPath("data/queue.snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 手工改坏成不存在的类别：必须静默回落，不能让整份快照加载失败。
        await File.WriteAllTextAsync(path, """
            [
              {
                "EventId": "weird-1",
                "SourceId": "opencode",
                "ContextKey": "ctx-weird",
                "Title": "手工写坏的 Kind",
                "Subtitle": null,
                "State": "Completed",
                "Timestamp": "2026-12-08T07:00:00+00:00",
                "RouteType": "terminal",
                "RoutePayload": {},
                "Kind": "something-else"
              }
            ]
            """);

        var loaded = await new JsonFileQueueStore(path).LoadAsync(CancellationToken.None);

        Assert.Equal(AgentTaskKind.Completed, Assert.Single(loaded).Kind);
    }

    [Fact]
    public async Task Snapshot_RoundTripsActionRequired()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.GetPath("data/queue.snapshot.json");
        var store = new JsonFileQueueStore(path);
        var original = EventFactory.Create(
            "pending-1", "workbuddy", "ctx-pending", AgentTaskState.Completed, T0, "任务等待确认，请处理",
            kind: AgentTaskKind.ActionRequired);

        await store.SaveAsync([original], CancellationToken.None);
        var reloaded = await store.LoadAsync(CancellationToken.None);

        var evt = Assert.Single(reloaded);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.Kind);
        Assert.True(evt.IsActionRequired);
    }

    [Fact]
    public async Task Debounce_MergesWhenKindFlipsFromCompletedToActionRequired()
    {
        // 同一次交互：先报"完成"、2 秒后转成"等待确认"。
        // 合并身份只看 SourceId + ContextKey，必须允许翻转，而不是各留一张卡片。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c1", "claude", "session-1", T0, "任务已完成"));
        await engine.EnqueueEventAsync(EventFactory.Create(
            "a1", "claude", "session-1", AgentTaskState.Completed, T0.AddSeconds(2), "等待批准写入",
            kind: AgentTaskKind.ActionRequired));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("a1", only.EventId);
        Assert.Equal("等待批准写入", only.Title);
        Assert.True(only.IsActionRequired);
    }

    [Fact]
    public async Task Debounce_MergesWhenKindFlipsFromActionRequiredToCompleted()
    {
        // 反向：用户批准后任务随即完成，卡片必须更新成"完成"，不能留着过时的"等待确认"。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Create(
            "a1", "claude", "session-1", AgentTaskState.Completed, T0, "等待批准",
            kind: AgentTaskKind.ActionRequired));
        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c1", "claude", "session-1", T0.AddSeconds(1), "任务已完成"));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal("a1", only.EventId);
        Assert.Equal("任务已完成", only.Title);
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsActionRequired);
    }

    [Fact]
    public async Task Debounce_MergeOutsideWindow_KeepsSeparateCards()
    {
        // 超出防抖窗口仍然要追加新卡片：那是两次独立的交互。
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromMilliseconds(3000));

        await engine.EnqueueEventAsync(EventFactory.Completed(
            "c1", "cursor", "chat", T0, "第一轮完成"));
        await engine.EnqueueEventAsync(EventFactory.Create(
            "a1", "cursor", "chat", AgentTaskState.Completed, T0.AddSeconds(5), "第二轮等待确认",
            kind: AgentTaskKind.ActionRequired));

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.False(items[0].IsActionRequired);
        Assert.True(items[1].IsActionRequired);
    }
}
