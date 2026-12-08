using System.Globalization;
using System.Windows;
using AgentCue.App.Converters;
using AgentCue.App.Services;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

/// <summary>
/// 待确认态的本地化文案与卡片视觉分层：
/// <list type="bullet">
///   <item>新增的 zh-CN / en-US 键 100% 对称，且不会回退成键名。</item>
///   <item>副标题 / 状态标签 / 强调色 / 角标可见性随 <c>Kind</c> 变化。</item>
/// </list>
/// 全部注入假的区域线索，绝不读取真实系统区域或配置目录。
/// </summary>
public class ActionRequiredLocalizationTests
{
    private static readonly string[] NewKeys =
    [
        "Island.CardActionRequiredSubtitle",
        "State.ActionRequired"
    ];

    [Fact]
    public void NewKeys_ExistInBothCatalogs()
    {
        var zh = LocalizationService.KeysFor("zh-CN").ToHashSet(StringComparer.Ordinal);
        var en = LocalizationService.KeysFor("en-US").ToHashSet(StringComparer.Ordinal);

        foreach (var key in NewKeys)
        {
            Assert.Contains(key, zh);
            Assert.Contains(key, en);
        }
    }

    [Fact]
    public void NewKeys_HaveDistinctNonKeyFallbackTextInBothLanguages()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");

        foreach (var key in NewKeys)
        {
            var zhText = zh.Get(key);
            var enText = en.Get(key);

            Assert.False(string.IsNullOrWhiteSpace(zhText));
            Assert.False(string.IsNullOrWhiteSpace(enText));
            Assert.NotEqual(key, zhText);
            Assert.NotEqual(key, enText);
            Assert.NotEqual(zhText, enText);
        }
    }

    [Fact]
    public void NewKeys_MatchRequiredWording()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");

        Assert.Equal("等待确认", zh.Get("State.ActionRequired"));
        Assert.Equal("Action Required", en.Get("State.ActionRequired"));
        Assert.Equal("等待你的确认", zh.Get("Island.CardActionRequiredSubtitle"));
        Assert.Equal("Waiting for your input", en.Get("Island.CardActionRequiredSubtitle"));
    }

    [Fact]
    public void Catalogs_RemainFullySymmetric()
    {
        var zh = LocalizationService.KeysFor("zh-CN").OrderBy(key => key, StringComparer.Ordinal).ToArray();
        var en = LocalizationService.KeysFor("en-US").OrderBy(key => key, StringComparer.Ordinal).ToArray();

        Assert.Equal(zh, en);
    }

    [Fact]
    public void CardSubtitle_FallsBackToActionRequiredCopy()
    {
        var converter = new CardSubtitleConverter(new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        Assert.Equal("等待你的确认", Convert(converter, Event(AgentTaskKind.ActionRequired, subtitle: null)));
        Assert.Equal("任务已完成", Convert(converter, Event(AgentTaskKind.Completed, subtitle: null)));
    }

    [Fact]
    public void CardSubtitle_PrefersExplicitSubtitle()
    {
        var converter = new CardSubtitleConverter(new LocalizationService("en-US", regionHint: () => "en-US"));

        Assert.Equal(
            "Cursor · session-1",
            Convert(converter, Event(AgentTaskKind.ActionRequired, subtitle: "Cursor · session-1")));
    }

    [Fact]
    public void CardSubtitle_StillAcceptsPlainString()
    {
        var converter = new CardSubtitleConverter(new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        Assert.Equal("纯文本", Convert(converter, "纯文本"));
        Assert.Equal("任务已完成", Convert(converter, (string?)null));
    }

    [Fact]
    public void StateLabel_ShowsActionRequiredCopy_OnlyForWaitingKinds()
    {
        var converter = new TaskStateLabelConverter(new LocalizationService("zh-CN", regionHint: () => "zh-CN"));

        Assert.Equal("等待确认", Convert(converter, Event(AgentTaskKind.ActionRequired, subtitle: null)));
        Assert.Equal("完成", Convert(converter, Event(AgentTaskKind.Completed, subtitle: null)));
        Assert.Equal("完成", Convert(converter, AgentTaskState.Completed));
    }

    [Fact]
    public void AccentBrush_UsesAmberForActionRequired_AndChannelColorOtherwise()
    {
        var converter = new CardAccentBrushConverter();

        var amber = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            Convert(converter, Event(AgentTaskKind.ActionRequired, subtitle: null)));
        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, amber.Color);
        Assert.True(amber.IsFrozen);

        var completed = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            Convert(converter, Event(AgentTaskKind.Completed, subtitle: null)));
        // 完成类沿用来源色，必须与琥珀色明确不同。
        Assert.NotEqual(CardAccentBrushConverter.ActionRequiredColor, completed.Color);
    }

    [Fact]
    public void BadgeVisibility_TracksIsActionRequired()
    {
        var converter = new BoolVisibilityConverter();

        Assert.Equal(Visibility.Visible, converter.Convert(true, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(false, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(null, typeof(Visibility), null, CultureInfo.InvariantCulture));
    }

    private static AgentTaskEvent Event(string kind, string? subtitle)
    {
        return new AgentTaskEvent(
            "e1",
            "claude",
            "ctx",
            "等待批准写入",
            subtitle,
            AgentTaskState.Completed,
            new DateTimeOffset(2026, 12, 8, 7, 0, 0, TimeSpan.Zero),
            "terminal",
            new Dictionary<string, string>(),
            kind);
    }

    private static object? Convert(System.Windows.Data.IValueConverter converter, object? value)
    {
        return converter.Convert(value, typeof(object), null, CultureInfo.InvariantCulture);
    }
}
