using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

/// <summary>
/// 兜底标题热切换、收起态语言通知、空队列悬浮与拖拽钳制。
/// 只用内存队列和注入的本地化服务，不读真实用户目录。
/// </summary>
public class IslandFallbackAndPlacementTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 10, 39, 29, TimeSpan.Zero);

    [Fact]
    public void FallbackTitles_SwitchLanguage_RealProjectNamesStay()
    {
        var l10n = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(engine, Dispatcher.CurrentDispatcher, localization: l10n);

        vm.Sync(
        [
            Event("real", "family-growth-bank", AgentTaskKind.Completed, T0, marker: null),
            Event("done", "任务已完成", AgentTaskKind.Completed, T0.AddSeconds(1), marker: null),
            Event("run", "任务执行中", AgentTaskKind.Running, T0.AddSeconds(2), marker: AgentTaskKind.Running)
        ]);

        Assert.Equal("任务执行中", vm.Tasks.Single(item => item.EventId == "run").Title);
        Assert.Equal("任务已完成", vm.Tasks.Single(item => item.EventId == "done").Title);

        l10n.SetLanguage("en-US");

        Assert.Equal("family-growth-bank", vm.Tasks.Single(item => item.EventId == "real").Title);
        Assert.Equal("Task completed", vm.Tasks.Single(item => item.EventId == "done").Title);
        Assert.Equal("Task Running", vm.Tasks.Single(item => item.EventId == "run").Title);
        Assert.Equal(IslandVisualState.Pill, vm.VisualState);

        l10n.SetLanguage("zh-CN");
        Assert.Equal("任务已完成", vm.Tasks.Single(item => item.EventId == "done").Title);
        Assert.Equal("family-growth-bank", vm.Tasks.Single(item => item.EventId == "real").Title);
    }

    [Fact]
    public void CollapsedPill_NotifiesCaptionImmediately_OnLanguageChange()
    {
        var l10n = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(engine, Dispatcher.CurrentDispatcher, localization: l10n);
        vm.Sync(
        [
            Event("r1", "任务执行中", AgentTaskKind.Running, T0, AgentTaskKind.Running),
            Event("r2", "任务执行中", AgentTaskKind.Running, T0.AddMinutes(1), AgentTaskKind.Running)
        ]);

        Assert.Equal(IslandVisualState.Pill, vm.VisualState);
        Assert.Equal("2 运行中", vm.PillCaption);

        var changed = new List<string>();
        vm.PropertyChanged += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.PropertyName))
            {
                changed.Add(args.PropertyName);
            }
        };

        l10n.SetLanguage("en-US");

        Assert.Equal(IslandVisualState.Pill, vm.VisualState);
        Assert.Equal("2 running", vm.PillCaption);
        Assert.Equal("Click to expand the task list", vm.PillHint);
        Assert.Contains(nameof(IslandViewModel.PillCaption), changed);
        Assert.Contains(nameof(IslandViewModel.PillHint), changed);
        Assert.Contains(nameof(IslandViewModel.IdleHint), changed);
        Assert.Contains(nameof(IslandViewModel.LanguageRevision), changed);
        Assert.True(vm.LanguageRevision > 0);
    }

    [Fact]
    public void EmptyQueue_CanHoverExpand_AndDragLocksCollapse()
    {
        var l10n = new LocalizationService("en-US", regionHint: () => "en-US");
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(engine, Dispatcher.CurrentDispatcher, localization: l10n);

        vm.Sync([]);
        Assert.Equal(IslandVisualState.Idle, vm.VisualState);
        Assert.Equal(0, vm.PendingCount);
        Assert.True(vm.IsQueueEmpty);

        vm.ExpandFromHover();
        Assert.Equal(IslandVisualState.Expanded, vm.VisualState);
        Assert.Equal("No pending tasks", vm.EmptyTitle);
        Assert.Equal("Drag header to move", vm.EmptyHint);

        vm.IsDragging = true;
        vm.CollapseFromHover();
        Assert.Equal(IslandVisualState.Expanded, vm.VisualState);

        vm.IsDragging = false;
        vm.CollapseFromHover();
        Assert.Equal(IslandVisualState.Idle, vm.VisualState);
    }

    [Fact]
    public void DragThreshold_AndClamp_ArePure()
    {
        Assert.Equal(4, IslandPlacement.DragThresholdPixels);
        Assert.Equal(120, IslandPlacement.HoverExpandDelayMilliseconds);
        Assert.Equal(250, IslandPlacement.HoverCollapseDelayMilliseconds);
        Assert.False(IslandPlacement.ExceedsDragThreshold(3, 3));
        Assert.True(IslandPlacement.ExceedsDragThreshold(4, 0));
        Assert.True(IslandPlacement.ExceedsDragThreshold(0, -4));

        var screen = new IslandPlacement.Bounds(0, 0, 800, 600);
        var clamped = IslandPlacement.Clamp(-40, 900, 200, 80, screen);
        Assert.Equal(0, clamped.Left);
        Assert.Equal(520, clamped.Top);

        var snapped = IslandPlacement.Place(100, 8, 200, 40, screen, [0, 600]);
        Assert.Equal(100, snapped.Left);
        Assert.Equal(0, snapped.Top);

        var monitors = new[]
        {
            new IslandPlacement.Bounds(0, 0, 1920, 1080),
            new IslandPlacement.Bounds(1920, 0, 1280, 800)
        };
        Assert.True(IslandPlacement.OriginOnAnyMonitor(2000, 10, monitors));
        Assert.False(IslandPlacement.OriginOnAnyMonitor(4000, 10, monitors));
    }

    private static AgentTaskEvent Event(string id, string title, string kind, DateTimeOffset timestamp, string? marker)
    {
        var payload = new Dictionary<string, string>();
        if (marker is not null)
        {
            payload[AgentTaskEvent.TitleFallbackKey] = marker;
        }

        return new AgentTaskEvent(
            id,
            "workbuddy",
            "ctx-" + id,
            title,
            null,
            kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed,
            timestamp,
            "app-window",
            payload,
            kind);
    }

    private sealed class MemoryStore : IQueueStore
    {
        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentTaskEvent>>([]);

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct) => Task.CompletedTask;
    }
}
