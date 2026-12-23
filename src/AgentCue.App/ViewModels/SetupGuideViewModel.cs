using System.Globalization;
using System.Windows.Media;
using AgentCue.App.Services;
using AgentCue.Collectors.Diagnostics;

namespace AgentCue.App.ViewModels;

/// <summary>引导窗中单个检测项的状态。</summary>
public enum SetupStatus
{
    /// <summary>已就绪（绿色）。</summary>
    Ready,

    /// <summary>待开启（黄色）。</summary>
    Pending,
}

/// <summary>引导窗中一行可勾选的检查项。</summary>
public sealed class SetupItemViewModel
{
    public SetupItemViewModel(string title, string detail, SetupStatus status, string? statusLabel = null)
    {
        Title = title;
        Detail = detail;
        Status = status;
        StatusLabelText = statusLabel ?? (IsReady ? "就绪" : "待开启");
    }

    public string Title { get; }

    public string Detail { get; }

    public SetupStatus Status { get; }

    public bool IsReady => Status == SetupStatus.Ready;

    public string StatusGlyph => IsReady ? "●" : "○";

    public string StatusLabel => StatusLabelText;

    /// <summary>状态文案（由本地化服务注入）。</summary>
    public string StatusLabelText { get; }

    public Brush StatusBrush => IsReady ? ReadyBrush : PendingBrush;

    private static readonly Brush ReadyBrush = Create(0x7C, 0xFF, 0xB2);

    private static readonly Brush PendingBrush = Create(0xE8, 0xC0, 0x5A);

    private static Brush Create(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>引导窗中一个分组的标题与检查项集合。</summary>
public sealed class SetupSectionViewModel
{
    public SetupSectionViewModel(string heading, string description, IEnumerable<SetupItemViewModel> items)
    {
        Heading = heading;
        Description = description;
        Items = items.ToArray();
    }

    public string Heading { get; }

    public string Description { get; }

    public IReadOnlyList<SetupItemViewModel> Items { get; }

    public bool IsAllReady => Items.All(item => item.IsReady);
}

/// <summary>
/// 把只读自检报告映射为界面模型。纯映射逻辑，不做任何 I/O。
/// 所有文案经 <see cref="LocalizationService"/> 取得，因此切换语言后重建实例即可刷新。
/// </summary>
public sealed class SetupGuideViewModel
{
    private readonly LocalizationService _l10n;

    public SetupGuideViewModel(EnvironmentCheckReport report)
        : this(report, LocalizationService.Current)
    {
    }

    public SetupGuideViewModel(EnvironmentCheckReport report, LocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(localization);
        _l10n = localization;
        Report = report;

        SystemSection = new SetupSectionViewModel(
            _l10n.Get("Setup.SystemHeading"),
            _l10n.Get("Setup.SystemDescription"),
            BuildSystemItems(report));

        BrowserSection = new SetupSectionViewModel(
            _l10n.Get("Setup.BrowserHeading"),
            _l10n.Get("Setup.BrowserDescription"),
            BuildBrowserItems(report));

        HookSection = new SetupSectionViewModel(
            _l10n.Get("Setup.HookHeading"),
            _l10n.Get("Setup.HookDescription"),
            BuildHookItems(report));

        Headline = _l10n.Get(report.NeedsGuidance
            ? "Setup.HeadlineNeedsGuidance"
            : "Setup.HeadlineReady");
        Subheadline = _l10n.Get(report.NeedsGuidance
            ? "Setup.SubheadlineNeedsGuidance"
            : "Setup.SubheadlineReady");
        CheckedAtText = _l10n.Format(
            "Setup.CheckedAt",
            report.CheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
    }

    public EnvironmentCheckReport Report { get; }

    public SetupSectionViewModel SystemSection { get; }

    public SetupSectionViewModel BrowserSection { get; }

    public SetupSectionViewModel HookSection { get; }

    public IReadOnlyList<SetupSectionViewModel> Sections => [SystemSection, BrowserSection, HookSection];

    public string Headline { get; }

    public string Subheadline { get; }

    public string CheckedAtText { get; }

    /// <summary>窗口标题（供 <c>SetupGuideWindow</c> 在切换语言时同步）。</summary>
    public string WindowTitle => _l10n.Get("Setup.Title");

    public string RecheckText => _l10n.Get("Setup.Recheck");

    public string OpenWindowsSettingsText => _l10n.Get("Setup.OpenWindowsSettings");

    public string FooterText => _l10n.Get("Setup.Footer");

    public string FeedbackText => _l10n.Get("Setup.Feedback");

    private SetupItemViewModel Item(string title, string detail, SetupStatus status)
    {
        var label = _l10n.Get(status == SetupStatus.Ready ? "Setup.StatusReady" : "Setup.StatusPending");
        return new SetupItemViewModel(title, detail, status, label);
    }

    private IEnumerable<SetupItemViewModel> BuildSystemItems(EnvironmentCheckReport report)
    {
        var toastDetail = report.SystemToastEnabled switch
        {
            false => _l10n.Get("Setup.SystemToastOff"),
            true => _l10n.Get("Setup.SystemToastOn"),
            _ => _l10n.Get("Setup.SystemToastUnset")
        };
        yield return Item(
            _l10n.Get("Setup.SystemToast"),
            toastDetail,
            report.SystemToastEnabled == false ? SetupStatus.Pending : SetupStatus.Ready);

        yield return Item(
            _l10n.Format("Setup.AppPermission", "Chrome"),
            report.ChromeApp.IsMuted
                ? _l10n.Format("Setup.AppMuted", "Chrome")
                : _l10n.Get("Setup.AppAllowed"),
            report.ChromeApp.IsMuted ? SetupStatus.Pending : SetupStatus.Ready);

        yield return Item(
            _l10n.Format("Setup.AppPermission", "Edge"),
            report.EdgeApp.IsMuted
                ? _l10n.Format("Setup.AppMuted", "Edge")
                : _l10n.Get("Setup.AppAllowed"),
            report.EdgeApp.IsMuted ? SetupStatus.Pending : SetupStatus.Ready);
    }

    private IEnumerable<SetupItemViewModel> BuildBrowserItems(EnvironmentCheckReport report)
    {
        foreach (var browser in report.Browsers)
        {
            var label = _l10n.Format("Setup.BrowserAiSites", browser.BrowserName);

            if (!browser.PreferencesFound)
            {
                yield return Item(
                    label,
                    browser.Installed
                        ? _l10n.Get("Setup.BrowserNoPrefsInstalled")
                        : _l10n.Get("Setup.BrowserNotInstalled"),
                    SetupStatus.Pending);
                continue;
            }

            var allowed = browser.Analysis.AllowedDomains;
            yield return Item(
                label,
                allowed.Count > 0
                    ? _l10n.Format("Setup.BrowserAuthorized", string.Join(_l10n.IsChinese ? "、" : ", ", allowed))
                    : _l10n.Get("Setup.BrowserNoneAuthorized"),
                allowed.Count > 0 ? SetupStatus.Ready : SetupStatus.Pending);

            foreach (var missing in browser.Analysis.MissingDomains)
            {
                yield return Item(
                    browser.BrowserName + " · " + missing,
                    _l10n.Format("Setup.BrowserMissingHint", missing),
                    SetupStatus.Pending);
            }
        }
    }

    private IEnumerable<SetupItemViewModel> BuildHookItems(EnvironmentCheckReport report)
    {
        yield return HookItem(report, "Cursor", HookStatusSummary.Cursor);
        yield return HookItem(report, "Claude Code", HookStatusSummary.Claude);
        yield return HookItem(report, "Codex", HookStatusSummary.Codex);
        yield return HookItem(report, "OpenCode", HookStatusSummary.OpenCode);
    }

    private SetupItemViewModel HookItem(EnvironmentCheckReport report, string label, string key)
    {
        var enabled = report.Hooks.IsEnabled(key);
        return Item(
            _l10n.Format("Setup.HookItem", label),
            _l10n.Get(enabled ? "Setup.HookEnabled" : "Setup.HookDisabled"),
            enabled ? SetupStatus.Ready : SetupStatus.Pending);
    }
}
