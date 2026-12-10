using System.ComponentModel;
using System.Runtime.CompilerServices;
using AgentCue.App.Services;

namespace AgentCue.App.ViewModels;

/// <summary>
/// 首次安装 3 步引导的界面状态。不读真实用户目录：文案来自注入的本地化服务，
/// 环境摘要与完成回调都由调用方提供。
/// </summary>
public sealed class OnboardingViewModel : INotifyPropertyChanged
{
    private readonly LocalizationService _l10n;
    private readonly Func<string> _environmentSummary;
    private readonly Func<Task> _sendDemo;
    private readonly Action _markCompleted;
    private int _step = 1;
    private string _environmentSummaryText;

    public OnboardingViewModel(
        LocalizationService localization,
        Func<string> environmentSummary,
        Func<Task> sendDemo,
        Action markCompleted)
    {
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(environmentSummary);
        ArgumentNullException.ThrowIfNull(sendDemo);
        ArgumentNullException.ThrowIfNull(markCompleted);
        _l10n = localization;
        _environmentSummary = environmentSummary;
        _sendDemo = sendDemo;
        _markCompleted = markCompleted;
        _environmentSummaryText = environmentSummary();
        _l10n.LanguageChanged += OnLanguageChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action? Completed;

    public int Step => _step;

    public bool IsStep1 => _step == 1;

    public bool IsStep2 => _step == 2;

    public bool IsStep3 => _step == 3;

    public bool CanGoBack => _step > 1;

    public bool CanGoNext => _step < 3;

    public string WindowTitle => _l10n.Get("Onboarding.WindowTitle");

    public string StepLabel => _l10n.Format("Onboarding.StepOf", _step);

    public string WelcomeTitle => _l10n.Get("Onboarding.WelcomeTitle");

    public string WelcomeBody => _l10n.Get("Onboarding.WelcomeBody");

    public string LegendRunning => _l10n.Get("Onboarding.LegendRunning");

    public string LegendCompleted => _l10n.Get("Onboarding.LegendCompleted");

    public string LegendAction => _l10n.Get("Onboarding.LegendAction");

    public string EnvironmentTitle => _l10n.Get("Onboarding.EnvironmentTitle");

    public string EnvironmentSummary => _environmentSummaryText;

    public string CapabilityHeading => _l10n.Get("Setup.CapabilityHeading");

    public string CapabilityNotice => _l10n.Get("Onboarding.CapabilityNotice");

    public string TryTitle => _l10n.Get("Onboarding.TryTitle");

    public string TryBody => _l10n.Get("Onboarding.TryBody");

    public string SendDemoLabel => _l10n.Get("Onboarding.SendDemo");

    public string StartLabel => _l10n.Get("Onboarding.Start");

    public string NextLabel => _l10n.Get("Onboarding.Next");

    public string BackLabel => _l10n.Get("Onboarding.Back");

    public string ChineseLanguageLabel => _l10n.Get("Tray.LanguageChinese");

    public string EnglishLanguageLabel => _l10n.Get("Tray.LanguageEnglish");

    public void Next()
    {
        if (_step >= 3)
        {
            return;
        }

        _step++;
        NotifyStep();
    }

    public void Back()
    {
        if (_step <= 1)
        {
            return;
        }

        _step--;
        NotifyStep();
    }

    public void UseChinese()
    {
        _l10n.SetLanguage(LocalizationService.ChineseSimplified);
    }

    public void UseEnglish()
    {
        _l10n.SetLanguage(LocalizationService.English);
    }

    public Task SendDemoAsync()
    {
        return _sendDemo();
    }

    public void Finish()
    {
        _markCompleted();
        Completed?.Invoke();
    }

    public void RefreshTexts()
    {
        _environmentSummaryText = _environmentSummary();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(StepLabel));
        OnPropertyChanged(nameof(WelcomeTitle));
        OnPropertyChanged(nameof(WelcomeBody));
        OnPropertyChanged(nameof(LegendRunning));
        OnPropertyChanged(nameof(LegendCompleted));
        OnPropertyChanged(nameof(LegendAction));
        OnPropertyChanged(nameof(EnvironmentTitle));
        OnPropertyChanged(nameof(EnvironmentSummary));
        OnPropertyChanged(nameof(CapabilityHeading));
        OnPropertyChanged(nameof(CapabilityNotice));
        OnPropertyChanged(nameof(TryTitle));
        OnPropertyChanged(nameof(TryBody));
        OnPropertyChanged(nameof(SendDemoLabel));
        OnPropertyChanged(nameof(StartLabel));
        OnPropertyChanged(nameof(NextLabel));
        OnPropertyChanged(nameof(BackLabel));
        OnPropertyChanged(nameof(ChineseLanguageLabel));
        OnPropertyChanged(nameof(EnglishLanguageLabel));
    }

    public void Dispose()
    {
        _l10n.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged()
    {
        RefreshTexts();
    }

    private void NotifyStep()
    {
        OnPropertyChanged(nameof(Step));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(StepLabel));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
