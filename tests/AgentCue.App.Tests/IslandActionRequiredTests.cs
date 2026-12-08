using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

/// <summary>
/// 灵动岛视图模型对待确认事件的响应：
/// 收起状态下也要能看出"最新一条在等我操作"，不能只靠展开后的卡片配色。
/// 使用内存队列与注入的本地化服务，完全不触碰真实数据目录。
/// </summary>
public class IslandActionRequiredTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnyActionRequiredInQueue_HighlightsBadge()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        var completed = Event("c1", AgentTaskKind.Completed, T0);
        var waiting = Event("a1", AgentTaskKind.ActionRequired, T0.AddMinutes(1));

        vm.Sync([completed]);
        Assert.False(vm.HasActionRequired);
        Assert.Equal("完成提醒", vm.LatestTitle);

        vm.Sync([completed, waiting]);
        Assert.True(vm.HasActionRequired);
        Assert.Equal("等待批准", vm.LatestTitle);

        // 待确认项被处理掉后，高亮必须消失。
        vm.Sync([completed]);
        Assert.False(vm.HasActionRequired);
    }

    [Fact]
    public void ActionRequiredOlderThanCompleted_StillHighlights()
    {
        // 关键回归：最新一条是"完成"、次新一条是"等确认"时，收起态仍必须提示。
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        var olderWaiting = Event("a1", AgentTaskKind.ActionRequired, T0);
        var newerCompleted = Event("c1", AgentTaskKind.Completed, T0.AddMinutes(5));

        vm.Sync([olderWaiting, newerCompleted]);

        Assert.Equal("完成提醒", vm.LatestTitle);
        Assert.True(vm.LatestIsActionRequired);
        Assert.True(vm.HasActionRequired);
    }

    [Fact]
    public void EmptyQueue_ClearsActionRequiredFlag()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("en-US", regionHint: () => "en-US"));

        vm.Sync([Event("a1", AgentTaskKind.ActionRequired, T0)]);
        Assert.True(vm.LatestIsActionRequired);

        vm.Sync([]);
        Assert.False(vm.LatestIsActionRequired);
        Assert.Equal(string.Empty, vm.LatestTitle);
        Assert.Equal(IslandVisualState.Idle, vm.VisualState);
    }

    [Fact]
    public void ActionRequiredBadge_IsLocalized()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var zh = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("zh-CN", regionHint: () => "zh-CN"));
        using var en = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("en-US", regionHint: () => "en-US"));

        Assert.Equal("等待确认", zh.ActionRequiredBadge);
        Assert.Equal("Action Required", en.ActionRequiredBadge);
        Assert.NotEqual(zh.CardDefaultSubtitle, zh.ActionRequiredBadge);
    }

    private static AgentTaskEvent Event(string id, string kind, DateTimeOffset timestamp)
    {
        return new AgentTaskEvent(
            id,
            "claude",
            "ctx-" + id,
            kind == AgentTaskKind.ActionRequired ? "等待批准" : "完成提醒",
            null,
            AgentTaskState.Completed,
            timestamp,
            "terminal",
            new Dictionary<string, string>(),
            kind);
    }

    private sealed class MemoryStore : IQueueStore
    {
        private IReadOnlyList<AgentTaskEvent> _items = [];

        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct)
        {
            return Task.FromResult(_items);
        }

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct)
        {
            _items = items.ToArray();
            return Task.CompletedTask;
        }
    }
}
