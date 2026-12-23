using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Collectors.Diagnostics;
using AgentCue.Core.Diagnostics;

namespace AgentCue.App.Views;

/// <summary>
/// 环境与权限自检窗。只读展示三类通道的就绪状态，并提供一键跳转系统通知设置。
/// 不修改任何系统或浏览器配置；语言切换时原地刷新全部文案，无需重开窗口。
/// </summary>
public partial class SetupGuideWindow : Window
{
    /// <summary>Windows 通知设置页的协议地址。</summary>
    public const string WindowsNotificationSettingsUri = "ms-settings:notifications";

    private readonly NotificationEnvironmentAdvisor _advisor;
    private readonly IReadOnlyList<string> _hookResults;
    private readonly bool _diagnostics;
    private readonly LocalizationService _l10n;

    public SetupGuideWindow(
        NotificationEnvironmentAdvisor advisor,
        IReadOnlyList<string> hookResults,
        bool diagnosticsEnabled = true,
        LocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(advisor);
        ArgumentNullException.ThrowIfNull(hookResults);
        InitializeComponent();
        _advisor = advisor;
        _hookResults = hookResults;
        _diagnostics = diagnosticsEnabled;
        _l10n = localization ?? LocalizationService.Current;
        _l10n.LanguageChanged += OnLanguageChanged;
        RefreshReport();
    }

    /// <summary>当前展示的报告（供测试与外部查询）。</summary>
    public EnvironmentCheckReport Report { get; private set; } = null!;

    /// <summary>重新执行一次只读自检并刷新界面。</summary>
    public void RefreshReport()
    {
        var report = _advisor.Check(_hookResults);
        Report = report;
        ApplyText();
        DiagnosticLog.Write("env-check", report.ToSummary(), _diagnostics);
    }

    protected override void OnClosed(EventArgs e)
    {
        _l10n.LanguageChanged -= OnLanguageChanged;
        base.OnClosed(e);
    }

    /// <summary>用当前报告 + 当前语言重建全部绑定，同时同步窗口标题与按钮文案。</summary>
    private void ApplyText()
    {
        var viewModel = new SetupGuideViewModel(Report, _l10n);
        DataContext = viewModel;
        Title = viewModel.WindowTitle;
        RecheckButton.Content = viewModel.RecheckText;
        OpenSettingsButton.Content = viewModel.OpenWindowsSettingsText;
        FooterText.Text = viewModel.FooterText;
        FeedbackLink.Text = viewModel.FeedbackText;
        CapabilityHeadingText.Text = _l10n.Get("Setup.CapabilityHeading");
        CapabilityNoticeText.Text = _l10n.Get("Onboarding.CapabilityNotice");
    }

    private void OnLanguageChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplyText));
            return;
        }

        ApplyText();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnRecheckClick(object sender, RoutedEventArgs e)
    {
        RefreshReport();
    }

    private void OnOpenWindowsSettingsClick(object sender, RoutedEventArgs e)
    {
        OpenWindowsNotificationSettings();
    }

    private void OnFeedbackClick(object sender, MouseButtonEventArgs e)
    {
        UnifiedFeedbackPortal.TryOpen(_l10n);
    }

    /// <summary>
    /// 打开系统通知设置页。<c>ms-settings:</c> 协议由 Windows 自行解析，
    /// 无需任何硬编码路径；失败时只记录诊断日志，绝不抛给用户。
    /// </summary>
    public static bool OpenWindowsNotificationSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo(WindowsNotificationSettingsUri)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("env-check", "open settings failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }
}
