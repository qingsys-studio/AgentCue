using System.Windows;
using AgentCue.App.Services;

namespace AgentCue.App;

public partial class CrashReportWindow : Window
{
    private readonly LocalizationService _l10n;
    private readonly Action? _openFeedback;
    private readonly string _report;

    public CrashReportWindow(LocalizationService localization, string report, Action? openFeedback = null)
    {
        InitializeComponent();
        _l10n = localization;
        _openFeedback = openFeedback;
        _report = report ?? string.Empty;
        ReportBox.Text = _report;
        TitleText.Text = _l10n.Get("Crash.WindowTitle");
        Title = TitleText.Text;
        BodyText.Text = _l10n.Get("Crash.Body");
        CopyButton.Content = _l10n.Get("Crash.Copy");
        FeedbackButton.Content = _l10n.Get("Crash.OpenFeedback");
        CloseButton.Content = _l10n.Get("Crash.Close");
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(_report))
            {
                Clipboard.SetText(_report);
            }
        }
        catch (Exception)
        {
            // 剪贴板被占用时保持窗口可用。
        }
    }

    private void OnFeedbackClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _openFeedback?.Invoke();
        }
        catch (Exception)
        {
            // 反馈窗打不开时，崩溃窗本身仍然留着。
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
