using AgentCue.Collectors.Notifications;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 通知通道补宿主锚点，以及权限提示从通知中心消失后把等待卡推进为 running。
/// 不写真实诊断日志，也不读取真实通知数据库。
/// </summary>
public sealed class ToastAnchorAndWithdrawalTests
{
    private const string PermissionXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>Requesting your permission</text><text>Allow this command</text>
        </binding></visual></toast>
        """;

    [Fact]
    public async Task DesktopNotification_WritesHostHwndAndProjectName()
    {
        var collector = new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new IdleFeed(),
            hostLocator: source => source == "antigravity"
                ? new DesktopHostWindow(4242, "Antigravity", "011-video-editing-workflow - Antigravity")
                : null);
        var events = new List<AgentTaskEvent>();
        collector.EventProduced += (_, evt) => events.Add(evt);

        await collector.HandleRawToastAsync(
            new RawToastNotification("electron.app.Antigravity", PermissionXml, DateTimeOffset.UtcNow, 101));

        var evt = Assert.Single(events);
        Assert.Equal("antigravity", evt.SourceId);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.NormalizedKind);
        Assert.Equal("4242", evt.RoutePayload[AgentTaskEvent.HostHwndKey]);
        Assert.Equal("011-video-editing-workflow", evt.RoutePayload["workspacePath"]);
        Assert.Equal("011-video-editing-workflow", evt.RoutePayload[AgentTaskEvent.ConversationTitleKey]);
    }

    [Fact]
    public async Task WithdrawnToast_FlipsActionRequiredCardToRunning()
    {
        var probe = new ScriptedProbe();
        probe.Present.Add(101);
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromSeconds(3));
        var collector = CreateCollector(probe, () => "已确认，继续执行中");
        collector.EventProduced += (_, evt) => engine.EnqueueEventAsync(evt).GetAwaiter().GetResult();

        await collector.HandleRawToastAsync(
            new RawToastNotification("electron.app.Antigravity", PermissionXml, DateTimeOffset.UtcNow, 101));
        Assert.Equal(AgentTaskKind.ActionRequired, Assert.Single(engine.GetSnapshot()).NormalizedKind);

        probe.Present.Clear();
        await collector.CheckWithdrawnAsync();

        var card = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Running, card.NormalizedKind);
        Assert.Equal(AgentTaskState.Running, card.State);
        Assert.Equal("已确认，继续执行中", card.Subtitle);
        Assert.Equal("toast:101", card.ContextKey);
    }

    [Fact]
    public async Task WithdrawnToast_LeavesCompletedCardUntouched()
    {
        var probe = new ScriptedProbe();
        probe.Present.Add(101);
        var engine = new TaskQueueEngine(new MemoryStore(), TimeSpan.FromSeconds(3));
        var collector = CreateCollector(probe, () => "Confirmed, resuming task");
        collector.EventProduced += (_, evt) => engine.EnqueueEventAsync(evt).GetAwaiter().GetResult();

        await collector.HandleRawToastAsync(
            new RawToastNotification("electron.app.Antigravity", PermissionXml, DateTimeOffset.UtcNow, 101));
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "http-done",
            "antigravity",
            @"E:\work\011-video-editing-workflow",
            "011-video-editing-workflow",
            null,
            AgentTaskState.Completed,
            DateTimeOffset.UtcNow.AddSeconds(2),
            "workspace",
            new Dictionary<string, string>
            {
                ["workspacePath"] = @"E:\work\011-video-editing-workflow"
            },
            AgentTaskKind.Completed));

        probe.Present.Clear();
        await collector.CheckWithdrawnAsync();

        var card = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Completed, card.NormalizedKind);
        Assert.Equal("011-video-editing-workflow", card.Title);
    }

    private static WindowsNotificationCollector CreateCollector(ScriptedProbe probe, Func<string> subtitle)
    {
        return new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new IdleFeed(),
            confirmedResumeSubtitle: subtitle,
            presenceProbe: probe);
    }

    private sealed class IdleFeed : INotificationFeedProvider
    {
        public string EngineName => "test-idle";

        public bool IsAvailable => true;

        public Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedProbe : INotificationPresenceProbe
    {
        public HashSet<long> Present { get; } = [];

        public Task<IReadOnlyCollection<long>> FindMissingAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
        {
            IReadOnlyCollection<long> missing = ids.Where(id => !Present.Contains(id)).ToArray();
            return Task.FromResult(missing);
        }
    }

    private sealed class MemoryStore : IQueueStore
    {
        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct)
        {
            return Task.FromResult<IReadOnlyList<AgentTaskEvent>>([]);
        }

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct)
        {
            return Task.CompletedTask;
        }
    }
}
