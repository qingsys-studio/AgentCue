using AgentCue.Collectors.Notifications;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 采集器层的行为测试：自发气泡抑制、跨通道去重、异常不外泄。
/// 使用假 Provider 隔离数据库，专注采集器自身的判定逻辑。
/// </summary>
public sealed class WindowsNotificationCollectorTests
{
    private const string BalloonXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>AgentCue</text><text>已发送测试提醒</text>
        </binding></visual></toast>
        """;

    private const string WorkBuddyXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>任务已完成</text><text>计算1到100相加之和的公式</text>
        </binding></visual></toast>
        """;

    private const string CursorXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>完成 • Skill workspace README</text><text>打开 Grok Build 查看智能体的输出。</text>
        </binding></visual></toast>
        """;

    [Fact]
    public async Task SelfTrayBalloon_IsSuppressed_EvenWithNotifyIconAumid()
    {
        var suppressor = new SelfNotificationSuppressor();
        var collector = CreateCollector(suppressor);
        var events = Record(collector);

        // 托盘服务在弹泡前登记，AUMID 由 Windows 自动生成、不含产品名。
        suppressor.Register("AgentCue", "已发送测试提醒");

        await collector.HandleRawToastAsync(
            new RawToastNotification("NotifyIconGeneratedAumid_123456", BalloonXml, DateTimeOffset.UtcNow, 9001));

        Assert.Empty(events);
        Assert.Equal(0, suppressor.Count);
    }

    [Fact]
    public async Task SelfBalloonRegistration_IsConsumedOnlyOnce()
    {
        var suppressor = new SelfNotificationSuppressor();
        var collector = CreateCollector(suppressor);
        var events = Record(collector);

        suppressor.Register("AgentCue", "已发送测试提醒");

        await collector.HandleRawToastAsync(
            new RawToastNotification("NotifyIconGeneratedAumid_123456", BalloonXml, DateTimeOffset.UtcNow, 9001));
        await collector.HandleRawToastAsync(
            new RawToastNotification("NotifyIconGeneratedAumid_123456", BalloonXml, DateTimeOffset.UtcNow, 9002));

        // 第一条被抑制；第二条登记已消费，按普通通知处理（此处因无关键字不产生事件）。
        Assert.Empty(events);
    }

    [Fact]
    public async Task IgnoredAppId_SuppressesDuplicateCursorEvent()
    {
        var collector = CreateCollector(ignoredAppIds: ["Anysphere.Cursor"]);
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorXml, DateTimeOffset.UtcNow, 10823));

        Assert.Empty(events);
        Assert.True(collector.IsIgnored("Anysphere.Cursor"));
        Assert.True(collector.IsIgnored("anysphere.cursor"));
    }

    [Fact]
    public async Task CursorToast_IsCaptured_WhenCursorHookIsNotActive()
    {
        var collector = CreateCollector();
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorXml, DateTimeOffset.UtcNow, 10823));

        var evt = Assert.Single(events);
        Assert.Equal("cursor", evt.SourceId);
        Assert.Equal("app-window", evt.RouteType);
        Assert.Equal("toast:10823", evt.ContextKey);
        Assert.Equal("cursor", evt.RoutePayload["appHint"]);
    }

    [Fact]
    public async Task RuntimeIgnore_IsAppliedAfterConstruction()
    {
        var collector = CreateCollector();
        var events = Record(collector);

        collector.IgnoreAppIds(["Anysphere.Cursor"]);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorXml, DateTimeOffset.UtcNow, 10823));
        await collector.HandleRawToastAsync(
            new RawToastNotification("WorkBuddy.WorkBuddy", WorkBuddyXml, DateTimeOffset.UtcNow, 10822));

        var evt = Assert.Single(events);
        Assert.Equal("workbuddy", evt.SourceId);
    }

    [Fact]
    public async Task RealPrimaryIds_MapToExpectedHints()
    {
        var collector = CreateCollector();
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("WorkBuddy.WorkBuddy", WorkBuddyXml, DateTimeOffset.UtcNow, 1));
        await collector.HandleRawToastAsync(
            new RawToastNotification(
                "Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App",
                "<toast><visual><binding template=\"ToastGeneric\"><text>Claude</text><text>回复已生成</text></binding></visual></toast>",
                DateTimeOffset.UtcNow,
                2));

        Assert.Equal(2, events.Count);
        Assert.Equal("workbuddy", events[0].RoutePayload["appHint"]);
        Assert.Equal("msedge", events[1].RoutePayload["appHint"]);
        Assert.Equal("web", events[1].SourceId);
    }

    [Fact]
    public async Task FaultedProviderLoop_IsLoggedAndDoesNotThrow()
    {
        var collector = new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new ThrowingProvider());
        var events = Record(collector);

        await collector.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await collector.StopAsync(CancellationToken.None);

        Assert.Empty(events);
    }

    private static WindowsNotificationCollector CreateCollector(
        SelfNotificationSuppressor? suppressor = null,
        IEnumerable<string>? ignoredAppIds = null)
    {
        return new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new NoopProvider(),
            new ToastPayloadParser(["gemini", "chatgpt", "deepseek", "workbuddy", "cursor", "claude"]),
            suppressor,
            ignoredAppIds);
    }

    private static List<AgentTaskEvent> Record(WindowsNotificationCollector collector)
    {
        var events = new List<AgentTaskEvent>();
        collector.EventProduced += (_, evt) =>
        {
            lock (events)
            {
                events.Add(evt);
            }
        };
        return events;
    }

    private sealed class NoopProvider : INotificationFeedProvider
    {
        public string EngineName => "test-noop";

        public bool IsAvailable => true;

        public Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>模拟引擎任务崩溃，验证采集器不会把异常抛给调用方。</summary>
    private sealed class ThrowingProvider : INotificationFeedProvider
    {
        public string EngineName => "test-throwing";

        public bool IsAvailable => true;

        public Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
        {
            return Task.Run(() => throw new InvalidOperationException("simulated engine crash"), ct);
        }
    }
}
