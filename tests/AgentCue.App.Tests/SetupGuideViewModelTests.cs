using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Collectors.Diagnostics;

namespace AgentCue.App.Tests;

public class SetupGuideViewModelTests
{
    private static EnvironmentCheckReport Report(params string[] hookResults)
    {
        return new EnvironmentCheckReport(
            SystemToastEnabled: true,
            ChromeApp: new AppNotificationState("Chrome", null),
            EdgeApp: new AppNotificationState("Edge", null),
            Browsers:
            [
                new BrowserAuthorization(
                    "Chrome",
                    Installed: true,
                    PreferencesFound: true,
                    new BrowserPreferenceAnalysis([new SiteAuthorization("chatgpt.com", SiteAuthorization.AllowSetting)]))
            ],
            Hooks: new HookStatusSummary(hookResults),
            CheckedAt: DateTimeOffset.UnixEpoch);
    }

    private static LocalizationService Zh() => new("zh-CN", uiCultureName: () => "zh-CN");

    private static LocalizationService En() => new("en-US", uiCultureName: () => "en-US");

    [Fact]
    public void ChineseViewModel_UsesChineseStrings()
    {
        var viewModel = new SetupGuideViewModel(Report("cursor:ok"), Zh());

        Assert.Equal("通知通道已就绪", viewModel.Headline);
        Assert.Equal("Windows 系统通知", viewModel.SystemSection.Heading);
        Assert.Equal("浏览器 Web AI 站点", viewModel.BrowserSection.Heading);
        Assert.Equal("本地开发工具钩子", viewModel.HookSection.Heading);
        Assert.Equal("重新检测", viewModel.RecheckText);
        Assert.Equal("就绪", viewModel.SystemSection.Items[0].StatusLabel);
    }

    [Fact]
    public void EnglishViewModel_UsesEnglishStrings()
    {
        var viewModel = new SetupGuideViewModel(Report("cursor:ok"), En());

        Assert.Equal("All notification channels are ready", viewModel.Headline);
        Assert.Equal("Windows notifications", viewModel.SystemSection.Heading);
        Assert.Equal("Recheck", viewModel.RecheckText);
        Assert.Equal("Ready", viewModel.SystemSection.Items[0].StatusLabel);
        Assert.DoesNotContain("通知", viewModel.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void HookSection_ListsAllFourTools_IncludingOpenCode()
    {
        var viewModel = new SetupGuideViewModel(Report("cursor:ok", "opencode:ok"), En());

        var titles = viewModel.HookSection.Items.Select(item => item.Title).ToArray();
        Assert.Equal(4, titles.Length);
        Assert.Contains("Cursor hook", titles);
        Assert.Contains("Claude Code hook", titles);
        Assert.Contains("Codex hook", titles);
        Assert.Contains("OpenCode hook", titles);
    }

    [Fact]
    public void OpenCodeHook_ShowsReadyWhenMounted()
    {
        var mounted = new SetupGuideViewModel(Report("opencode:ok"), En());
        var openCode = mounted.HookSection.Items.Single(item => item.Title.StartsWith("OpenCode", StringComparison.Ordinal));
        Assert.True(openCode.IsReady);
        Assert.Equal("Mounted (--emit channel)", openCode.Detail);

        var notFound = new SetupGuideViewModel(Report("opencode:not-found"), En());
        var openCodeMissing = notFound.HookSection.Items.Single(item => item.Title.StartsWith("OpenCode", StringComparison.Ordinal));
        Assert.False(openCodeMissing.IsReady);
    }

    [Fact]
    public void NeedsGuidanceHeadline_DiffersFromReadyHeadline()
    {
        var needsGuidance = new EnvironmentCheckReport(
            SystemToastEnabled: false,
            ChromeApp: new AppNotificationState("Chrome", null),
            EdgeApp: new AppNotificationState("Edge", null),
            Browsers: [],
            Hooks: HookStatusSummary.Empty,
            CheckedAt: DateTimeOffset.UnixEpoch);

        var zh = new SetupGuideViewModel(needsGuidance, Zh());
        Assert.Equal("还有若干通知通道未开启", zh.Headline);

        var en = new SetupGuideViewModel(needsGuidance, En());
        Assert.Equal("A few notification channels are still disabled", en.Headline);
    }

    [Fact]
    public void BrowserMissingHint_IsLocalized()
    {
        var report = new EnvironmentCheckReport(
            SystemToastEnabled: true,
            ChromeApp: new AppNotificationState("Chrome", null),
            EdgeApp: new AppNotificationState("Edge", null),
            Browsers:
            [
                new BrowserAuthorization(
                    "Chrome",
                    Installed: true,
                    PreferencesFound: true,
                    new BrowserPreferenceAnalysis([new SiteAuthorization("gemini.google.com", null)]))
            ],
            Hooks: HookStatusSummary.Empty,
            CheckedAt: DateTimeOffset.UnixEpoch);

        var zh = new SetupGuideViewModel(report, Zh());
        var zhHint = zh.BrowserSection.Items.Single(item => item.Title.Contains("gemini.google.com", StringComparison.Ordinal));
        Assert.Contains("地址栏左侧将通知设为「允许」", zhHint.Detail, StringComparison.Ordinal);

        var en = new SetupGuideViewModel(report, En());
        var enHint = en.BrowserSection.Items.Single(item => item.Title.Contains("gemini.google.com", StringComparison.Ordinal));
        Assert.Contains("Set notifications to Allowed", enHint.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SectionDescriptions_AreLocalizedPerLanguage()
    {
        var zh = new SetupGuideViewModel(Report(), Zh());
        var en = new SetupGuideViewModel(Report(), En());

        Assert.NotEqual(zh.SystemSection.Description, en.SystemSection.Description);
        Assert.NotEqual(zh.HookSection.Description, en.HookSection.Description);
        Assert.NotEqual(zh.FooterText, en.FooterText);
    }
}
