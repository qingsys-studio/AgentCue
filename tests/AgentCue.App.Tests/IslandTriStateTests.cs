using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

public class IslandTriStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, true, true, 3, "action-required")]
    [InlineData(false, true, true, 2, "completed")]
    [InlineData(false, false, true, 1, "running")]
    [InlineData(false, false, false, 0, "idle")]
    public void CollapsedVisualState_UsesPriority(bool action, bool completed, bool running, int count, string expected)
    {
        Assert.Equal(
            expected,
            IslandViewModel.ResolveCollapsedVisualState(action, completed, running, count));
    }

    [Fact]
    public void Sync_SortsActionRequiredThenCompletedThenRunning()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        vm.Sync(
        [
            Event("run-new", AgentTaskKind.Running, T0.AddMinutes(3)),
            Event("done-old", AgentTaskKind.Completed, T0),
            Event("wait-old", AgentTaskKind.ActionRequired, T0.AddMinutes(1)),
            Event("done-new", AgentTaskKind.Completed, T0.AddMinutes(2)),
            Event("run-old", AgentTaskKind.Running, T0.AddMinutes(-1))
        ]);

        Assert.Equal(
            ["wait-old", "done-new", "done-old", "run-new", "run-old"],
            vm.Tasks.Select(item => item.EventId).ToArray());
        Assert.Equal(AgentTaskKind.ActionRequired, vm.CollapsedVisualState);
        Assert.True(vm.HasCompleted);
        Assert.True(vm.HasRunning);
        Assert.Equal(2, vm.RunningCount);
        Assert.Equal(2, vm.ReadyCount);
    }

    [Fact]
    public void RunningOnly_UsesRunningCaption()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        vm.Sync(
        [
            Event("r1", AgentTaskKind.Running, T0),
            Event("r2", AgentTaskKind.Running, T0.AddMinutes(1))
        ]);

        Assert.Equal(AgentTaskKind.Running, vm.CollapsedVisualState);
        Assert.Equal("2 运行中", vm.PillCaption);
        Assert.Equal(2, vm.RunningCount);
        Assert.Equal(0, vm.ReadyCount);
        Assert.False(vm.HasCompleted);
    }

    [Fact]
    public void EmptyQueue_IsIdle()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: new LocalizationService("en-US", regionHint: () => "en-US"));

        vm.Sync([]);
        Assert.Equal(IslandViewModel.CollapsedIdle, vm.CollapsedVisualState);
        Assert.False(vm.HasRunning);
        Assert.False(vm.HasCompleted);
    }

    private static AgentTaskEvent Event(string id, string kind, DateTimeOffset timestamp)
    {
        return new AgentTaskEvent(
            id,
            "cursor",
            "ctx-" + id,
            id,
            null,
            kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed,
            timestamp,
            "workspace",
            new Dictionary<string, string>(),
            kind);
    }

    private sealed class MemoryStore : IQueueStore
    {
        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentTaskEvent>>([]);

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
