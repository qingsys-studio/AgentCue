using System.Diagnostics;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 引擎 1：官方 WinRT <c>UserNotificationListener</c> 预留位。
/// 该 API 要求 MSIX / Sparse Package 包身份，绿色单文件进程无法调用；
/// 未打包时 <see cref="IsAvailable"/> 为 <c>false</c>，由数据库直通引擎接管。
/// </summary>
public sealed class WinRtNotificationFeedProvider : INotificationFeedProvider
{
    private readonly Func<bool> _hasIdentity;

    public WinRtNotificationFeedProvider(Func<bool>? hasIdentity = null)
    {
        _hasIdentity = hasIdentity ?? PackageIdentityDetector.HasPackageIdentity;
    }

    public string EngineName => "winrt-listener";

    public bool IsAvailable => _hasIdentity();

    public Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            Debug.WriteLine("[AgentCue] winrt feed skipped: no package identity");
            return Task.CompletedTask;
        }

        // 预留位：具备包身份时在此接入 UserNotificationListener.Current.GetNotificationsAsync。
        // 绿色单文件产品默认走数据库直通引擎，这里保持空实现以免构建期引入 WinRT 投影。
        Debug.WriteLine("[AgentCue] winrt feed available but listener bridge not wired");
        return Task.CompletedTask;
    }
}
