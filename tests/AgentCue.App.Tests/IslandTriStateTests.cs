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
        Assert.Equal("运行中 2", vm.PillCaption);
        Assert.Equal("2", vm.BadgeText);
        Assert.Equal(2, vm.RunningCount);
        Assert.Equal(0, vm.ReadyCount);
        Assert.False(vm.HasCompleted);
    }

    [Fact]
    public void SingleTask_CollapsedCaption_ShowsStatusCount_AndFollowsLanguage()
    {
        var l10n = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: l10n);

        vm.Sync([Event("only-one", AgentTaskKind.Running, T0, "026-AgentCue")]);

        Assert.Equal(1, vm.PendingCount);
        Assert.Equal("运行中 1", vm.PillCaption);
        Assert.Equal("1", vm.BadgeText);

        l10n.SetLanguage("en-US");
        Assert.Equal("1 Running", vm.PillCaption);

        vm.Sync([Event("only-done", AgentTaskKind.Completed, T0.AddSeconds(1), "026-AgentCue")]);
        Assert.Equal("1 Done", vm.PillCaption);

        l10n.SetLanguage("zh-CN");
        Assert.Equal("已完成 1", vm.PillCaption);
    }

    [Fact]
    public void WebCardSubtitle_UsesLocalizedReplyWording_AndReplacesLegacyText()
    {
        var l10n = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var converter = new AgentCue.App.Converters.CardSubtitleConverter(l10n);

        var webRunning = new AgentTaskEvent(
            "web-1",
            "gemini",
            "browser-tab:10",
            "多智能体灵动岛 - Google Gemini",
            string.Empty,
            AgentTaskState.Running,
            T0,
            "workspace",
            new Dictionary<string, string> { ["tabDomain"] = "gemini.google.com", ["channel"] = "xhr" },
            AgentTaskKind.Running);
        var legacyCompleted = new AgentTaskEvent(
            "web-2",
            "gemini",
            "browser-tab:10",
            "多智能体灵动岛 - Google Gemini",
            "网页生成完成",
            AgentTaskState.Completed,
            T0.AddSeconds(5),
            "workspace",
            new Dictionary<string, string> { ["tabDomain"] = "gemini.google.com" },
            AgentTaskKind.Completed);

        Assert.Equal("正在回复中", converter.Convert(webRunning, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("回复已完成", converter.Convert(legacyCompleted, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

        l10n.SetLanguage("en-US");
        Assert.Equal("Replying…", converter.Convert(webRunning, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Reply ready", converter.Convert(legacyCompleted, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void MultipleTasks_CollapsedCaption_ShowsOnlyNonZeroSegments()
    {
        var l10n = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromMilliseconds(1));
        using var vm = new IslandViewModel(engine, Dispatcher.CurrentDispatcher, localization: l10n);

        vm.Sync(
        [
            Event("run-a", AgentTaskKind.Running, T0, "alpha"),
            Event("run-b", AgentTaskKind.Running, T0.AddMinutes(1), "beta"),
            Event("done", AgentTaskKind.Completed, T0.AddMinutes(2), "gamma")
        ]);

        Assert.Equal(3, vm.PendingCount);
        Assert.Equal("运行中 2 · 已完成 1", vm.PillCaption);
        Assert.Equal("3", vm.BadgeText);
        Assert.DoesNotContain("+", vm.PillCaption, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", vm.PillCaption, StringComparison.Ordinal);

        vm.Sync(
        [
            Event("run", AgentTaskKind.Running, T0, "alpha"),
            Event("wait", AgentTaskKind.ActionRequired, T0.AddMinutes(1), "beta"),
            Event("done-a", AgentTaskKind.Completed, T0.AddMinutes(2), "gamma"),
            Event("done-b", AgentTaskKind.Completed, T0.AddMinutes(3), "delta")
        ]);

        Assert.Equal("运行中 1 · 待确认 1 · 已完成 2", vm.PillCaption);
        Assert.Equal(AgentTaskKind.ActionRequired, vm.CollapsedVisualState);

        l10n.SetLanguage("en-US");
        Assert.Equal("1 Running · 1 Action · 2 Done", vm.PillCaption);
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

    private static AgentTaskEvent Event(string id, string kind, DateTimeOffset timestamp, string? title = null)
    {
        return new AgentTaskEvent(
            id,
            "cursor",
            "ctx-" + id,
            title ?? id,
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
