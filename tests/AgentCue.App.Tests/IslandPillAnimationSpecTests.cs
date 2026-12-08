using AgentCue.App.Converters;
using AgentCue.App.Services;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

/// <summary>
/// 收起态胶囊动效的数值契约与双态配色测试。
/// <para>
/// 这些数值是"视觉契约"：被后续重构悄悄改坏时用户只会觉得"没以前好看"，
/// 很难归因。这里锁死 BlurRadius / Scale / Opacity 区间与两种状态的主色。
/// </para>
/// </summary>
public class IslandPillAnimationSpecTests
{
    [Fact]
    public void GlowBreathingRange_MatchesSpec()
    {
        // ① 外框发光：BlurRadius 8→22，Opacity 0.35→0.95。
        Assert.Equal(8, IslandPillAnimationSpec.GlowBlurMin);
        Assert.Equal(22, IslandPillAnimationSpec.GlowBlurMax);
        Assert.Equal(0.35, IslandPillAnimationSpec.GlowOpacityMin);
        Assert.Equal(0.95, IslandPillAnimationSpec.GlowOpacityMax);
    }

    [Fact]
    public void DotPulseAndHaloRange_MatchesSpec()
    {
        // ② 光点脉冲 1.0→1.35；扩散光环 1.0→2.1 且 0.85→0 淡出。
        Assert.Equal(1.0, IslandPillAnimationSpec.DotScaleMin);
        Assert.Equal(1.35, IslandPillAnimationSpec.DotScaleMax);
        Assert.Equal(1.0, IslandPillAnimationSpec.HaloScaleMin);
        Assert.Equal(2.1, IslandPillAnimationSpec.HaloScaleMax);
        Assert.Equal(0.85, IslandPillAnimationSpec.HaloOpacityMax);
        Assert.Equal(0, IslandPillAnimationSpec.HaloOpacityMin);
    }

    [Fact]
    public void InnerGlowRange_MatchesSpec()
    {
        // ③ 内底色光晕：0.08→0.24。
        Assert.Equal(0.08, IslandPillAnimationSpec.InnerGlowOpacityMin);
        Assert.Equal(0.24, IslandPillAnimationSpec.InnerGlowOpacityMax);
    }

    [Fact]
    public void BreathCycle_IsOneAndHalfSeconds()
    {
        // 单程 0.75s，AutoReverse 往复一次 = 1.5s（需求的呼吸周期）。
        Assert.Equal(0.75, IslandPillAnimationSpec.BreathHalfCycleSeconds);
        Assert.Equal(1.5, IslandPillAnimationSpec.BreathFullCycleSeconds);
        Assert.Equal(1.5, IslandPillAnimationSpec.HaloDurationSeconds);
    }

    [Fact]
    public void StatusColors_AreHighContrastPair()
    {
        // 完成态：电光青 #00F5D4 / 发光 #00C2FF。
        Assert.Equal("#00F5D4", IslandPillAnimationSpec.CompletedMainColor);
        Assert.Equal("#00C2FF", IslandPillAnimationSpec.CompletedGlowColor);

        // 待确认：琥珀橙 #FF9F1C / 核心亮色 #FFD166。
        Assert.Equal("#FF9F1C", IslandPillAnimationSpec.ActionRequiredMainColor);
        Assert.Equal("#FFD166", IslandPillAnimationSpec.ActionRequiredCoreColor);

        // 两组主色必须在色相上明显不同（青 vs 橙）。
        var cyan = CardAccentBrushConverter.CompletedColor;
        var amber = CardAccentBrushConverter.ActionRequiredColor;
        Assert.True(Math.Abs(cyan.R - amber.R) > 200, "红通道差异不足，青/橙区分度不够");
        Assert.True(amber.R > cyan.R && cyan.B > amber.B, "色相方向应为 橙偏向 R、青偏向 B");
    }

    [Fact]
    public void AccentBrush_SwitchesByKind()
    {
        var converter = new CardAccentBrushConverter();

        var waiting = converter.Convert(
            Event(AgentTaskKind.ActionRequired),
            typeof(object),
            null,
            System.Globalization.CultureInfo.InvariantCulture);
        var done = converter.Convert(
            Event(AgentTaskKind.Completed),
            typeof(object),
            null,
            System.Globalization.CultureInfo.InvariantCulture);

        var waitingBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(waiting);
        var doneBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(done);

        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, waitingBrush.Color);
        Assert.Equal(CardAccentBrushConverter.CompletedColor, doneBrush.Color);
        Assert.NotEqual(waitingBrush.Color, doneBrush.Color);
    }

    [Fact]
    public void StatusBrushConverter_ResolvesAllChannels()
    {
        var converter = new StatusBrushConverter();
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        // 主色通道
        var mainWaiting = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(AgentTaskKind.ActionRequired, typeof(object), null, culture));
        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, mainWaiting.Color);

        // bool 入参同样可用
        var mainDone = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(false, typeof(object), null, culture));
        Assert.Equal(CardAccentBrushConverter.CompletedColor, mainDone.Color);

        // color 通道返回 Color，供 DropShadowEffect.Color 直接赋值
        var colorWaiting = Assert.IsType<System.Windows.Media.Color>(
            converter.Convert(AgentTaskKind.ActionRequired, typeof(object), "color", culture));
        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, colorWaiting);

        // glow 通道
        var glowDone = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(AgentTaskKind.Completed, typeof(object), "glow", culture));
        Assert.True(glowDone.IsFrozen);
    }

    private static AgentTaskEvent Event(string kind)
    {
        return new AgentTaskEvent(
            "e1",
            "cursor",
            "ctx",
            "标题",
            null,
            AgentTaskState.Completed,
            new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
            "app-window",
            new Dictionary<string, string>(),
            kind);
    }
}
