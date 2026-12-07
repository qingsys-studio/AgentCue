using System.Diagnostics;
using System.Windows;
using AgentCue.App.Views;
using AgentCue.Collectors.Diagnostics;
using AgentCue.Core.Diagnostics;

namespace AgentCue.App.Services;

/// <summary>
/// 启动期环境自检的门面：持有只读自检器与钩子结果来源，
/// 负责写摘要日志、按防打扰原则决定是否引导，以及打开引导窗。
/// </summary>
internal sealed class EnvironmentSelfCheckService
{
    private readonly NotificationEnvironmentAdvisor _advisor;
    private readonly Func<IReadOnlyList<string>> _hookResults;
    private readonly bool _diagnostics;
    private readonly LocalizationService _l10n;
    private EnvironmentCheckReport? _lastReport;

    public EnvironmentSelfCheckService(
        NotificationEnvironmentAdvisor advisor,
        Func<IReadOnlyList<string>> hookResults,
        bool diagnosticsEnabled,
        LocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(advisor);
        ArgumentNullException.ThrowIfNull(hookResults);
        _advisor = advisor;
        _hookResults = hookResults;
        _diagnostics = diagnosticsEnabled;
        _l10n = localization ?? LocalizationService.Current;
    }

    public NotificationEnvironmentAdvisor Advisor => _advisor;

    public IReadOnlyList<string> HookResults => _hookResults();

    /// <summary>最近一次自检结果（未执行过则为 <c>null</c>）。</summary>
    public EnvironmentCheckReport? LastReport => _lastReport;

    /// <summary>执行一次只读自检并把摘要写入诊断日志。</summary>
    public EnvironmentCheckReport Check()
    {
        var report = _advisor.Check(HookResults);
        _lastReport = report;
        DiagnosticLog.Write("env-check", report.ToSummary(), _diagnostics);
        return report;
    }

    /// <summary>
    /// 启动期智能静默检测：仅当系统通知总开关关闭，或所有浏览器均未授权 AI 站点且无任何钩子时，
    /// 才返回需要引导的报告；配置良好的用户返回 <c>null</c>，零打扰。
    /// </summary>
    public EnvironmentCheckReport? CheckForStartupGuidance()
    {
        var report = Check();
        if (!report.NeedsGuidance)
        {
            return null;
        }

        DiagnosticLog.Write(
            "env-check",
            "startup guidance required: toast=" + (report.SystemToastDisabled ? "off" : "on")
            + " browserAi=no hooks=" + (report.AnyHookEnabled ? "on" : "none"),
            _diagnostics);
        return report;
    }

    /// <summary>打开引导窗；已有实例时仅前置激活。</summary>
    public void ShowGuide()
    {
        try
        {
            var existing = Application.Current?.Windows
                .OfType<SetupGuideWindow>()
                .FirstOrDefault(window => window.IsLoaded);
            if (existing is not null)
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }

                existing.Activate();
                return;
            }

            var window = new SetupGuideWindow(_advisor, HookResults, _diagnostics, _l10n);
            window.Show();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] open setup guide failed: {ex}");
        }
    }
}
