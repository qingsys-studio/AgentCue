using AgentCue.Collectors.Notifications;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// Cursor 去重由"整应用屏蔽"升级为"按语义精准过滤"的行为测试：
/// <list type="bullet">
///   <item>完成类系统通知 → 抑制（避免与 stop 钩子重复）。</item>
///   <item>审批 / 选择类系统通知 → 放行，并标记为 <c>action-required</c>。</item>
/// </list>
/// 使用假 Provider 隔离数据库，绝不读取真实通知库。
/// </summary>
public sealed class CursorSemanticDedupTests
{
    private const string CursorCompletedXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>完成 • Skill workspace README</text><text>打开 Grok Build 查看智能体的输出。</text>
        </binding></visual></toast>
        """;

    private const string CursorApprovalXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>Cursor</text><text>Waiting for your approval to run this command</text>
        </binding></visual></toast>
        """;

    private const string CursorPermissionXiTongXml = """
        <toast><visual><binding template="ToastGeneric">
          <text>Cursor 需要确认</text><text>智能体请求执行终端命令，请确认</text>
        </binding></visual></toast>
        """;

    [Fact]
    public async Task CursorCompletedToast_IsSuppressed_WhenHookActive()
    {
        var collector = CreateCollector();
        collector.SuppressCompletedOnly(["Anysphere.Cursor"]);
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorCompletedXml, DateTimeOffset.UtcNow, 501));

        Assert.Empty(events);
        Assert.True(collector.IsCompletedOnlySuppressed("Anysphere.Cursor"));
        Assert.True(collector.IsCompletedOnlySuppressed("anysphere.cursor"));
        Assert.True(collector.IsCompletedOnlySuppressed("Anysphere.Cursor.App"));
    }

    [Fact]
    public async Task CursorApprovalToast_IsReleasedAsActionRequired_WhenHookActive()
    {
        var collector = CreateCollector();
        collector.SuppressCompletedOnly(["Anysphere.Cursor"]);
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorApprovalXml, DateTimeOffset.UtcNow, 502));

        var evt = Assert.Single(events);
        Assert.Equal("cursor", evt.SourceId);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.Kind);
        Assert.True(evt.IsActionRequired);
        Assert.Equal("toast:502", evt.ContextKey);
    }

    [Fact]
    public async Task CursorChineseConfirmationToast_IsReleasedAsActionRequired()
    {
        var collector = CreateCollector();
        collector.SuppressCompletedOnly(["Anysphere.Cursor"]);
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorPermissionXiTongXml, DateTimeOffset.UtcNow, 503));

        var evt = Assert.Single(events);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.Kind);
    }

    [Fact]
    public async Task CursorToast_IsFullyCaptured_WhenHookNotActive()
    {
        // 未启用钩子时不做任何语义抑制：完成类通知也必须进来，否则就漏提醒了。
        var collector = CreateCollector();
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification("Anysphere.Cursor", CursorCompletedXml, DateTimeOffset.UtcNow, 504));

        var evt = Assert.Single(events);
        Assert.Equal(AgentTaskKind.Completed, evt.Kind);
        Assert.False(collector.IsCompletedOnlySuppressed("Anysphere.Cursor"));
    }

    [Fact]
    public async Task CompletedOnlySuppression_DoesNotAffectOtherApps()
    {
        var collector = CreateCollector();
        collector.SuppressCompletedOnly(["Anysphere.Cursor"]);
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification(
                "WorkBuddy.WorkBuddy",
                "<toast><visual><binding template=\"ToastGeneric\"><text>任务已完成</text><text>求和计算</text></binding></visual></toast>",
                DateTimeOffset.UtcNow,
                505));

        var evt = Assert.Single(events);
        Assert.Equal("workbuddy", evt.SourceId);
        Assert.Equal(AgentTaskKind.Completed, evt.Kind);
    }

    [Fact]
    public async Task WorkBuddyWaitingToast_IsActionRequired_ThroughCollector()
    {
        var collector = CreateCollector();
        var events = Record(collector);

        await collector.HandleRawToastAsync(
            new RawToastNotification(
                "WorkBuddy.WorkBuddy",
                "<toast><visual><binding template=\"ToastGeneric\"><text>WorkBuddy</text><text>任务等待确认，请处理</text></binding></visual></toast>",
                DateTimeOffset.UtcNow,
                506));

        var evt = Assert.Single(events);
        Assert.Equal(AgentTaskKind.ActionRequired, evt.Kind);
        Assert.Equal("workbuddy", evt.SourceId);
        Assert.Equal("app-window", evt.RouteType);
    }

    [Fact]
    public void SuppressCompletedOnly_IsAdditiveAndIdempotent()
    {
        var collector = CreateCollector();

        collector.SuppressCompletedOnly(["Anysphere.Cursor"]);
        collector.SuppressCompletedOnly(["Anysphere.Cursor", "  ", null!]);
        collector.SuppressCompletedOnly(["Some.Other.App"]);

        Assert.Equal(2, collector.CompletedOnlySuppressedAppIds.Count);
        Assert.True(collector.IsCompletedOnlySuppressed("Some.Other.App"));
        // 语义抑制不等于整体忽略：IsIgnored 必须仍然为 false。
        Assert.False(collector.IsIgnored("Anysphere.Cursor"));
    }

    private static WindowsNotificationCollector CreateCollector()
    {
        return new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new NoopProvider(),
            new ToastPayloadParser(["gemini", "chatgpt", "deepseek", "workbuddy", "cursor", "claude"]));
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
}
