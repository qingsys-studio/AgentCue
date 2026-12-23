using System.Diagnostics;
using System.IO;
using System.Windows;
using AgentCue.App.Views;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Storage;

namespace AgentCue.App.Services;

/// <summary>
/// 浏览器扩展相关能力的门面：启动期静默部署、连接状态探测、引导窗开关。
/// <para>
/// 把"路径解析 + 资源读取 + 日志开关"集中在一处，避免 App 启动流程里
/// 散落三四个参数各写一遍，也让单元测试可以只注入临时目录。
/// </para>
/// </summary>
internal sealed class BrowserExtensionService
{
    private readonly AppPaths _paths;
    private readonly bool _diagnostics;
    private readonly Func<bool?>? _probeConnected;

    /// <param name="paths">应用路径集合（决定展开目录）。</param>
    /// <param name="diagnosticsEnabled">是否写诊断日志。</param>
    /// <param name="probeConnected">
    /// 探测扩展是否已连接。返回 <c>null</c> 表示无法判断。
    /// 由 App 注入，内部依赖采集器的在线扩展登记，不在本类里直连采集器。
    /// </param>
    public BrowserExtensionService(
        AppPaths paths,
        bool diagnosticsEnabled,
        Func<bool?>? probeConnected = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _diagnostics = diagnosticsEnabled;
        _probeConnected = probeConnected;
    }

    /// <summary>扩展展开目录。</summary>
    public string TargetDirectory => BrowserExtensionDeployer.ResolveTargetDirectory(_paths.RootDirectory);

    /// <summary>
    /// 启动期静默同步：版本不一致或文件缺失就解压覆盖。
    /// 永不抛异常——主程序启动不能因为扩展部署失败而中断。
    /// </summary>
    public ExtensionDeployResult SyncOnStartup()
    {
        try
        {
            using var archive = BrowserExtensionDeployer.OpenEmbeddedArchive();
            return BrowserExtensionDeployer.Sync(TargetDirectory, archive, _diagnostics);
        }
        catch (Exception ex)
        {
            // 连资源流打开都可能失败（极端裁剪的发布产物），同样只记日志。
            DiagnosticLog.Write(
                BrowserExtensionDeployer.LogCategory,
                "startup sync threw: " + ex.GetType().Name + ": " + ex.Message,
                _diagnostics);
            return ExtensionDeployResult.Failed("startup sync threw: " + ex.Message);
        }
    }

    /// <summary>扩展是否已连接。无法判断时返回 <c>null</c>。</summary>
    public bool? IsConnected() => _probeConnected?.Invoke();

    /// <summary>
    /// 打开引导窗；已有实例时仅前置激活。
    /// 返回被打开（或激活）的窗口，无法打开时返回 <c>null</c>。
    /// </summary>
    public BrowserExtensionGuideWindow? ShowGuide(
        RulesConfig? rules,
        Action<bool>? persistDismissed,
        LocalizationService? localization = null)
    {
        try
        {
            var existing = Application.Current?.Windows
                .OfType<BrowserExtensionGuideWindow>()
                .FirstOrDefault(window => window.IsLoaded);
            if (existing is not null)
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }

                existing.Activate();
                return existing;
            }

            var window = new BrowserExtensionGuideWindow(
                TargetDirectory,
                localization ?? LocalizationService.Current,
                dismissed: rules?.BrowserExtensionGuideDismissed ?? false,
                persistDismissed: persistDismissed,
                probeConnected: _probeConnected);
            window.Show();
            return window;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write(
                BrowserExtensionDeployer.LogCategory,
                "open guide failed: " + ex.GetType().Name + ": " + ex.Message,
                _diagnostics);
            Debug.WriteLine($"[AgentCue] open extension guide failed: {ex}");
            return null;
        }
    }

    /// <summary>
    /// 首次启动是否需要自动弹出引导：用户没关过，且当前没检测到扩展连接。
    /// 采集器未运行时（<see cref="IsConnected"/> 为 <c>null</c>）按"未连接"处理，
    /// 因为此时用户确实还没装好。
    /// </summary>
    public bool ShouldPromptOnStartup(RulesConfig? rules)
    {
        if (rules is null || rules.BrowserExtensionGuideDismissed)
        {
            return false;
        }

        return IsConnected() != true;
    }
}
