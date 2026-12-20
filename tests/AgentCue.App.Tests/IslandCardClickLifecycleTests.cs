using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Routers;

namespace AgentCue.App.Tests;

/// <summary>
/// 点击卡片的生命周期。只用内存队列和注入的路由，不读真实用户目录。
/// </summary>
public class IslandCardClickLifecycleTests
{
    [Fact]
    public async Task ClickRunning_WhenActivationSucceeds_KeepsCard()
    {
        var harness = await ClickAsync(AgentTaskKind.Running, activateSucceeds: true);

        Assert.Contains(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
        Assert.Contains(harness.ViewModel.Tasks, item => item.EventId == "card-1");
        Assert.Empty(harness.Notices);
    }

    [Fact]
    public async Task ClickRunning_WhenActivationFails_KeepsCardAndNotifies()
    {
        var harness = await ClickAsync(AgentTaskKind.Running, activateSucceeds: false);

        Assert.Contains(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
        Assert.Contains(harness.ViewModel.Tasks, item => item.EventId == "card-1");
        Assert.Contains("目标窗口已关闭", harness.Notices);
    }

    [Fact]
    public async Task ClickCompleted_RemovesCardAfterRoute()
    {
        var harness = await ClickAsync(AgentTaskKind.Completed, activateSucceeds: true);

        Assert.DoesNotContain(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
        Assert.DoesNotContain(harness.ViewModel.Tasks, item => item.EventId == "card-1");
        Assert.Empty(harness.Notices);
    }

    [Fact]
    public async Task ClickCompleted_WhenActivationFails_StillRemovesCard()
    {
        var harness = await ClickAsync(AgentTaskKind.Completed, activateSucceeds: false);

        Assert.DoesNotContain(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
        Assert.Contains("目标窗口已关闭", harness.Notices);
    }

    [Fact]
    public async Task ClickActionRequired_KeepsCard()
    {
        var harness = await ClickAsync(AgentTaskKind.ActionRequired, activateSucceeds: true);

        Assert.Contains(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
    }

    [Fact]
    public async Task ClickActionRequired_WhenActivationFails_KeepsCard()
    {
        var harness = await ClickAsync(AgentTaskKind.ActionRequired, activateSucceeds: false);

        Assert.Contains(harness.Engine.GetSnapshot(), item => item.EventId == "card-1");
        Assert.Contains(harness.ViewModel.Tasks, item => item.EventId == "card-1");
    }

    [Fact]
    public async Task HeartbeatUpdate_SyncsTasksInPlace_WithoutResettingCollection_AndAllowsDismiss()
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromHours(1));
        var localization = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var viewModel = new IslandViewModel(engine, Dispatcher.CurrentDispatcher, localization: localization);
        var t0 = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "running-1",
            "claude",
            "ctx-claude",
            "demo-repo",
            null,
            AgentTaskState.Running,
            t0,
            "hwnd",
            new Dictionary<string, string> { ["sourceId"] = "claude", ["hwnd"] = "999999" },
            AgentTaskKind.Running));
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "running-2",
            "cursor",
            "ctx-cursor",
            "026-AgentCue",
            null,
            AgentTaskState.Running,
            t0.AddSeconds(1),
            "workspace",
            new Dictionary<string, string> { ["sourceId"] = "cursor", ["workspacePath"] = @"E:\work\026-AgentCue" },
            AgentTaskKind.Running));

        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.Tasks.CollectionChanged += (_, args) => actions.Add(args.Action);

        // 另一张卡片持续心跳刷新时，不应触发 Clear()/Reset 销毁整棵卡片控件树。
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "running-2-hb",
            "cursor",
            "ctx-cursor",
            "026-AgentCue",
            "工具调用: Shell",
            AgentTaskState.Running,
            t0.AddSeconds(2),
            "workspace",
            new Dictionary<string, string>
            {
                ["sourceId"] = "cursor",
                ["workspacePath"] = @"E:\work\026-AgentCue",
                [AgentTaskEvent.ToolActionKey] = "工具调用: Shell"
            },
            AgentTaskKind.Running));

        Assert.DoesNotContain(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal(2, viewModel.Tasks.Count);

        await viewModel.DismissTaskAsync("running-1");
        Assert.DoesNotContain(viewModel.Tasks, item => item.EventId == "running-1");
        Assert.DoesNotContain(engine.GetSnapshot(), item => item.EventId == "running-1");
    }

    private static async Task<Harness> ClickAsync(string kind, bool activateSucceeds)
    {
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromHours(1));
        var router = new TaskRouter([new ScriptedActivator("workspace", activateSucceeds)]);
        var localization = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var viewModel = new IslandViewModel(
            engine,
            Dispatcher.CurrentDispatcher,
            router,
            localization: localization);
        var notices = new List<string>();
        viewModel.NotificationRaised += (_, args) => notices.Add(args.Message);

        var state = kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed;
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "card-1",
            "cursor",
            "ctx-card-1",
            "sample task",
            null,
            state,
            new DateTimeOffset(2026, 12, 14, 0, 56, 38, TimeSpan.Zero),
            "workspace",
            new Dictionary<string, string>
            {
                ["sourceId"] = "cursor",
                ["workspacePath"] = "sample-repo"
            },
            kind));

        Assert.Contains(viewModel.Tasks, item => item.EventId == "card-1");
        await viewModel.SelectTaskAsync("card-1");
        return new Harness(engine, viewModel, notices);
    }

    private sealed record Harness(TaskQueueEngine Engine, IslandViewModel ViewModel, List<string> Notices);

    private sealed class ScriptedActivator : ITargetActivator
    {
        private readonly string _routeType;
        private readonly bool _success;

        public ScriptedActivator(string routeType, bool success)
        {
            _routeType = routeType;
            _success = success;
        }

        public bool CanHandle(string routeType)
        {
            return string.Equals(routeType, _routeType, StringComparison.OrdinalIgnoreCase);
        }

        public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
        {
            return Task.FromResult(_success);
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
