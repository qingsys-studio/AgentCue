namespace AgentCue.Collectors.Http;

/// <summary>
/// 浏览器扩展配对请求的确认回调。
/// <para>
/// 采集器本身没有 UI，也无法弹窗；它只负责把"有扩展想接入"这件事
/// 连同扩展标识交给宿主（AgentCue 主程序），由宿主决定是否放行。
/// </para>
/// <para>
/// 实现必须满足两点：
/// <list type="number">
///   <item>在 UI 线程上弹一个极简确认框（允许 / 拒绝）；</item>
///   <item>绝不阻塞 HTTP 线程过久——超时按拒绝处理。</item>
/// </list>
/// </para>
/// </summary>
public interface IBrowserPairingPrompt
{
    /// <summary>
    /// 询问用户是否允许该扩展接入。
    /// </summary>
    /// <param name="extensionOrigin">扩展来源，形如 <c>chrome-extension://abcdef</c>。</param>
    /// <param name="cancellationToken">取消令牌（HTTP 超时或服务停止）。</param>
    /// <returns>用户点「允许」返回 <c>true</c>；拒绝、关闭或超时返回 <c>false</c>。</returns>
    Task<bool> ConfirmAsync(string extensionOrigin, CancellationToken cancellationToken);
}
