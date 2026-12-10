using System.Windows;
using System.Windows.Input;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;

namespace AgentCue.App;

/// <summary>
/// 首次安装的 3 步轻量引导。非模态，不阻塞后台采集。
/// </summary>
public partial class OnboardingWindow : Window
{
    private readonly OnboardingViewModel _viewModel;

    public OnboardingWindow(
        LocalizationService localization,
        Func<string> environmentSummary,
        Func<Task> sendDemo,
        Action markCompleted)
    {
        InitializeComponent();
        _viewModel = new OnboardingViewModel(localization, environmentSummary, sendDemo, markCompleted);
        DataContext = _viewModel;
        _viewModel.Completed += OnCompleted;
    }

    private void OnCompleted()
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.Completed -= OnCompleted;
        _viewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Back();
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Next();
    }

    private void OnChineseClick(object sender, RoutedEventArgs e)
    {
        _viewModel.UseChinese();
    }

    private void OnEnglishClick(object sender, RoutedEventArgs e)
    {
        _viewModel.UseEnglish();
    }

    private async void OnSendDemoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.SendDemoAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
        }
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Finish();
    }
}
