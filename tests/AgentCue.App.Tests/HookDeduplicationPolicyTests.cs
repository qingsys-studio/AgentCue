using AgentCue.App.Services;
using AgentCue.Collectors.Notifications;
using AgentCue.Core.Config;

namespace AgentCue.App.Tests;

/// <summary>
/// 钩子去重策略装配：Cursor 钩子启用时只抑制"完成类"系统通知，
/// 而不是整应用屏蔽（否则审批 / 选择类提醒会被一起误杀）。
/// 使用假 Provider，绝不读取真实通知数据库或用户配置。
/// </summary>
public class HookDeduplicationPolicyTests
{
    [Fact]
    public void CursorHookActive_SuppressesCompletedOnly_NotWholeApp()
    {
        var collector = CreateCollector();

        CollectorHostService.ApplyHookDeduplication(collector, ["cursor:ok", "claude:ok"]);

        Assert.True(collector.IsCompletedOnlySuppressed(CollectorHostService.CursorPrimaryId));
        // 关键回归：不能退化成整应用忽略，否则 action-required 也会被丢。
        Assert.False(collector.IsIgnored(CollectorHostService.CursorPrimaryId));
        Assert.Empty(collector.IgnoredAppIds);
    }

    [Fact]
    public void CursorHookInactive_LeavesNotificationChannelUntouched()
    {
        var collector = CreateCollector();

        CollectorHostService.ApplyHookDeduplication(collector, ["cursor:skipped", "claude:ok"]);

        Assert.False(collector.IsCompletedOnlySuppressed(CollectorHostService.CursorPrimaryId));
        Assert.False(collector.IsIgnored(CollectorHostService.CursorPrimaryId));
        Assert.Empty(collector.CompletedOnlySuppressedAppIds);
    }

    [Fact]
    public void RepeatedApplication_IsIdempotent()
    {
        var collector = CreateCollector();

        CollectorHostService.ApplyHookDeduplication(collector, ["cursor:ok"]);
        CollectorHostService.ApplyHookDeduplication(collector, ["cursor:ok"]);

        Assert.Single(collector.CompletedOnlySuppressedAppIds);
    }

    [Fact]
    public void AntigravityHookActive_SuppressesCompletedOnly()
    {
        var collector = CreateCollector();

        CollectorHostService.ApplyHookDeduplication(collector, ["antigravity:ok", "cursor:skipped"]);

        Assert.True(collector.IsCompletedOnlySuppressed(CollectorHostService.AntigravityPrimaryId));
        Assert.False(collector.IsIgnored(CollectorHostService.AntigravityPrimaryId));
        Assert.False(collector.IsCompletedOnlySuppressed(CollectorHostService.CursorPrimaryId));
    }

    private static WindowsNotificationCollector CreateCollector()
    {
        return new WindowsNotificationCollector(
            new RulesConfig { EnableDiagnosticsLog = false },
            new NoopProvider(),
            new ToastPayloadParser(["cursor", "claude", "workbuddy"]));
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
