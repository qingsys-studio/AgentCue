using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Routers;

namespace AgentCue.App.Tests;

public class ForegroundDwellTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 3, 0, 0, TimeSpan.Zero);
    private static readonly IntPtr Host = new(88001);

    [Fact]
    public async Task SingleCompletedCard_SameHwnd_IsDismissed()
    {
        var engine = await EngineWith(Card("done", AgentTaskKind.Completed, "对话A", "对话A"));
        var viewModel = ViewModel(engine, activeTitle: null);

        await viewModel.OnForegroundDwelledAsync(Host);

        Assert.Empty(engine.GetSnapshot());
    }

    [Fact]
    public async Task ParallelCompletedCards_RemoveOnlyTheActiveConversation()
    {
        var engine = await EngineWith(
            Card("card-a", AgentTaskKind.Completed, "对话A", "对话A"),
            Card("card-b", AgentTaskKind.Completed, "对话B", "对话B"));
        var viewModel = ViewModel(engine, activeTitle: "对话A");

        await viewModel.OnForegroundDwelledAsync(Host);

        var left = Assert.Single(engine.GetSnapshot());
        Assert.Equal("card-b", left.EventId);
        Assert.Equal("对话B", left.Title);
    }

    [Fact]
    public async Task RunningAndActionRequired_StayAfterDwell()
    {
        var engine = await EngineWith(
            Card("run", AgentTaskKind.Running, "对话A", "对话A"),
            Card("wait", AgentTaskKind.ActionRequired, "对话B", "对话B"));
        var viewModel = ViewModel(engine, activeTitle: "对话A");

        await viewModel.OnForegroundDwelledAsync(Host);

        var items = engine.GetSnapshot();
        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.EventId == "run");
        Assert.Contains(items, item => item.EventId == "wait");
    }

    [Fact]
    public async Task DwellTimer_ResetsUntilTheSameWindowStays()
    {
        var seen = new List<long>();
        using var monitor = new ForegroundWindowMonitor(TimeSpan.FromMilliseconds(60), installHook: false);
        monitor.ForegroundDwelled += (_, args) => seen.Add(args.Hwnd.ToInt64());

        monitor.NotifyForeground(new IntPtr(11));
        await Task.Delay(25);
        monitor.NotifyForeground(new IntPtr(22));
        await Task.Delay(160);

        Assert.Equal(new long[] { 22 }, seen.ToArray());
        Assert.Equal(TimeSpan.FromMilliseconds(1800), ForegroundWindowMonitor.DefaultDwell);
    }

    private static IslandViewModel ViewModel(TaskQueueEngine engine, string? activeTitle)
    {
        var localization = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        return new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            localization: localization,
            sessionNavigator: new ScriptedSessions(activeTitle));
    }

    private static async Task<TaskQueueEngine> EngineWith(params AgentTaskEvent[] events)
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromHours(1));
        foreach (var evt in events)
        {
            await engine.EnqueueEventAsync(evt);
        }

        return engine;
    }

    private static AgentTaskEvent Card(string eventId, string kind, string title, string conversation)
    {
        var state = kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed;
        return new AgentTaskEvent(
            eventId,
            "cursor",
            "ctx-" + eventId,
            title,
            conversation,
            state,
            T0,
            "hwnd",
            new Dictionary<string, string>
            {
                [AgentTaskEvent.HostHwndKey] = Host.ToInt64().ToString(),
                [AgentTaskEvent.ConversationTitleKey] = conversation
            },
            kind);
    }

    private sealed class ScriptedSessions : ISessionNavigator
    {
        private readonly string? _title;

        public ScriptedSessions(string? title)
        {
            _title = title;
        }

        public Task<bool> TryOpenSessionAsync(SessionFocusRequest request, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(false);
        }

        public string? TryGetActiveSessionTitle(IntPtr hwnd)
        {
            return _title;
        }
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
