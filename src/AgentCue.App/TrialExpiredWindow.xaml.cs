using System.Windows;
using AgentCue.App.Services;

namespace AgentCue.App;

public partial class TrialExpiredWindow : Window
{
    private readonly LocalizationService _l10n;
    private readonly Action _openFeedback;
    private readonly Func<Task> _checkUpdate;
    private readonly Action _exit;

    public TrialExpiredWindow(
        LocalizationService localization,
        Action openFeedback,
        Func<Task> checkUpdate,
        Action exit)
    {
        InitializeComponent();
        _l10n = localization;
        _openFeedback = openFeedback;
        _checkUpdate = checkUpdate;
        _exit = exit;
        TitleText.Text = _l10n.Get("Trial.ExpiredTitle");
        Title = TitleText.Text;
        BodyText.Text = _l10n.Get("Trial.ExpiredBody");
        FeedbackButton.Content = _l10n.Get("Trial.Feedback");
        UpdateButton.Content = _l10n.Get("Trial.CheckUpdate");
        ExitButton.Content = _l10n.Get("Trial.Exit");
    }

    public void SetStatus(string text)
    {
        StatusText.Text = text ?? string.Empty;
    }

    private void OnFeedbackClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _openFeedback();
        }
        catch (Exception)
        {
            // 反馈窗失败时到期窗保持打开。
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        try
        {
            await _checkUpdate().ConfigureAwait(true);
        }
        catch (Exception)
        {
            SetStatus(_l10n.Get("Trial.UpdateFailed"));
        }
        finally
        {
            UpdateButton.IsEnabled = true;
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        _exit();
    }
}
