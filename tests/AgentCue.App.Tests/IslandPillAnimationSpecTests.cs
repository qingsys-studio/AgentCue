using AgentCue.App.Converters;
using AgentCue.App.Services;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

/// <summary>
/// 收起态胶囊三态动效的数值契约。
/// </summary>
public class IslandPillAnimationSpecTests
{
    [Fact]
    public void ActionRequiredBreath_IsTheStrongestCycle()
    {
        Assert.Equal(8, IslandPillAnimationSpec.ActionRequiredBlurMin);
        Assert.Equal(22, IslandPillAnimationSpec.ActionRequiredBlurMax);
        Assert.Equal(0.40, IslandPillAnimationSpec.ActionRequiredGlowOpacityMin);
        Assert.Equal(0.95, IslandPillAnimationSpec.ActionRequiredGlowOpacityMax);
        Assert.Equal(1.4, IslandPillAnimationSpec.ActionRequiredCycleSeconds);
        Assert.Equal(1.0, IslandPillAnimationSpec.ActionRequiredDotScaleMin);
        Assert.Equal(1.35, IslandPillAnimationSpec.ActionRequiredDotScaleMax);
        Assert.Equal(2.1, IslandPillAnimationSpec.ActionRequiredHaloScaleMax);
        Assert.Equal(0.85, IslandPillAnimationSpec.ActionRequiredHaloOpacityMax);
        Assert.Equal(0, IslandPillAnimationSpec.ActionRequiredHaloOpacityMin);
        Assert.Equal(0.10, IslandPillAnimationSpec.ActionRequiredInnerOpacityMin);
        Assert.Equal(0.26, IslandPillAnimationSpec.ActionRequiredInnerOpacityMax);
    }

    [Fact]
    public void CompletedBreath_IsQuieterThanActionRequired()
    {
        Assert.Equal(6, IslandPillAnimationSpec.CompletedBlurMin);
        Assert.Equal(18, IslandPillAnimationSpec.CompletedBlurMax);
        Assert.Equal(0.35, IslandPillAnimationSpec.CompletedGlowOpacityMin);
        Assert.Equal(0.85, IslandPillAnimationSpec.CompletedGlowOpacityMax);
        Assert.Equal(1.8, IslandPillAnimationSpec.CompletedCycleSeconds);
        Assert.Equal(1.15, IslandPillAnimationSpec.CompletedDotScaleMax);
        Assert.Equal(0.08, IslandPillAnimationSpec.CompletedInnerOpacityMin);
        Assert.Equal(0.20, IslandPillAnimationSpec.CompletedInnerOpacityMax);
        Assert.True(IslandPillAnimationSpec.CompletedCycleSeconds > IslandPillAnimationSpec.ActionRequiredCycleSeconds);
    }

    [Fact]
    public void RunningBreath_IsTheMostRestrained()
    {
        Assert.Equal(2.4, IslandPillAnimationSpec.RunningCycleSeconds);
        Assert.Equal(1.06, IslandPillAnimationSpec.RunningDotScaleMax);
        Assert.True(IslandPillAnimationSpec.RunningDotScaleMax < IslandPillAnimationSpec.CompletedDotScaleMax);
        Assert.True(IslandPillAnimationSpec.RunningCycleSeconds > IslandPillAnimationSpec.CompletedCycleSeconds);
        Assert.Equal("#38BDF8", IslandPillAnimationSpec.RunningMainColor);
        Assert.Equal("#7DD3FC", IslandPillAnimationSpec.RunningSoftColor);
    }

    [Fact]
    public void StatusColors_AreHighContrastPair()
    {
        Assert.Equal("#00F5D4", IslandPillAnimationSpec.CompletedMainColor);
        Assert.Equal("#00C2FF", IslandPillAnimationSpec.CompletedGlowColor);
        Assert.Equal("#FF9F1C", IslandPillAnimationSpec.ActionRequiredMainColor);
        Assert.Equal("#FFD166", IslandPillAnimationSpec.ActionRequiredCoreColor);

        var cyan = CardAccentBrushConverter.CompletedColor;
        var amber = CardAccentBrushConverter.ActionRequiredColor;
        var running = CardAccentBrushConverter.RunningColor;
        Assert.True(Math.Abs(cyan.R - amber.R) > 200);
        Assert.True(amber.R > cyan.R && cyan.B > amber.B);
        Assert.Equal(0x38, running.R);
        Assert.Equal(0xBD, running.G);
        Assert.Equal(0xF8, running.B);
    }

    [Fact]
    public void AccentBrush_SwitchesByKind()
    {
        var converter = new CardAccentBrushConverter();
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        var waiting = Brush(converter.Convert(Event(AgentTaskKind.ActionRequired), typeof(object), null, culture));
        var done = Brush(converter.Convert(Event(AgentTaskKind.Completed), typeof(object), null, culture));
        var running = Brush(converter.Convert(Event(AgentTaskKind.Running, AgentTaskState.Running), typeof(object), null, culture));

        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, waiting);
        Assert.Equal(CardAccentBrushConverter.CompletedColor, done);
        Assert.Equal(CardAccentBrushConverter.RunningColor, running);
    }

    [Fact]
    public void StatusBrushConverter_ResolvesAllChannels()
    {
        var converter = new StatusBrushConverter();
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        var mainWaiting = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(AgentTaskKind.ActionRequired, typeof(object), null, culture));
        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, mainWaiting.Color);

        var mainDone = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(false, typeof(object), null, culture));
        Assert.Equal(CardAccentBrushConverter.CompletedColor, mainDone.Color);

        var mainRunning = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(AgentTaskKind.Running, typeof(object), null, culture));
        Assert.Equal(CardAccentBrushConverter.RunningColor, mainRunning.Color);

        var colorWaiting = Assert.IsType<System.Windows.Media.Color>(
            converter.Convert(AgentTaskKind.ActionRequired, typeof(object), "color", culture));
        Assert.Equal(CardAccentBrushConverter.ActionRequiredColor, colorWaiting);

        var glowDone = Assert.IsType<System.Windows.Media.SolidColorBrush>(
            converter.Convert(AgentTaskKind.Completed, typeof(object), "glow", culture));
        Assert.True(glowDone.IsFrozen);
    }

    private static System.Windows.Media.Color Brush(object value)
    {
        return Assert.IsType<System.Windows.Media.SolidColorBrush>(value).Color;
    }

    private static AgentTaskEvent Event(string kind, AgentTaskState state = AgentTaskState.Completed)
    {
        return new AgentTaskEvent(
            "e1",
            "cursor",
            "ctx",
            "标题",
            null,
            state,
            new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
            "app-window",
            new Dictionary<string, string>(),
            kind);
    }
}
