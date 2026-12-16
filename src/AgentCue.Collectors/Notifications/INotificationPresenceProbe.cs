namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 询问一组通知 Id 是否还在系统通知中心里。
/// 查询失败时必须返回空集合，不能把暂时读不到的通知误报成已撤回。
/// </summary>
public interface INotificationPresenceProbe
{
    Task<IReadOnlyCollection<long>> FindMissingAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
}
