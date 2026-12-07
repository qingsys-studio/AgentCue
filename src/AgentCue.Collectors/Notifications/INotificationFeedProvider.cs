namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 一条原始系统 Toast：应用标识、XML 载荷与到达时间。
/// </summary>
public sealed record RawToastNotification(
    string AppId,
    string PayloadXml,
    DateTimeOffset ArrivalTime,
    long Id);

/// <summary>
/// 统一的通知总线引擎。实现方各自负责取数与增量判定，只把新通知交给回调。
/// </summary>
public interface INotificationFeedProvider
{
    string EngineName { get; }

    /// <summary>是否可在当前环境启用。</summary>
    bool IsAvailable { get; }

    Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct);
}
