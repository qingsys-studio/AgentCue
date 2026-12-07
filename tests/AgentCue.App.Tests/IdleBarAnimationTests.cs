using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 静息态悬浮条动画的数学契约测试。
/// <para>
/// 直接断言"某个时刻光带在哪、亮度多少"，比试图截屏或跑 Storyboard 稳定得多，
/// 且能在动画参数被悄悄改坏时立刻报警。
/// </para>
/// </summary>
public class IdleBarAnimationTests
{
    [Fact]
    public void Geometry_MatchesXamlHostSize()
    {
        // 与 MainWindow.xaml 的 IdleBarHost 宽高保持一致。
        Assert.Equal(120, IdleBarAnimationSpec.BarWidth);
        Assert.Equal(6, IdleBarAnimationSpec.BarHeight);

        // 光带只有容器的一半，才有"窄亮带扫过"的观感。
        Assert.Equal(60, IdleBarAnimationSpec.SheenWidth);
        Assert.True(IdleBarAnimationSpec.SheenWidth < IdleBarAnimationSpec.BarWidth);
    }

    [Fact]
    public void Sheen_TravelsFullyOutsideOnBothEnds()
    {
        // 起点在左外侧、终点在右外侧，循环回卷时不会露出硬边。
        Assert.Equal(-IdleBarAnimationSpec.SheenWidth, IdleBarAnimationSpec.SheenStartX);
        Assert.Equal(IdleBarAnimationSpec.BarWidth, IdleBarAnimationSpec.SheenEndX);

        // 起点处光带右边缘 = -60 + 60 = 0，刚好贴在容器左边界外。
        Assert.Equal(0, IdleBarAnimationSpec.SheenStartX + IdleBarAnimationSpec.SheenWidth);
        // 终点处光带左边缘 = 120，刚好离开容器右边界。
        Assert.Equal(IdleBarAnimationSpec.BarWidth, IdleBarAnimationSpec.SheenEndX);
    }

    [Fact]
    public void Sheen_MovesMonotonicallyAcrossOneCycle()
    {
        var previous = double.MinValue;
        for (var ms = 0; ms < 2400; ms += 100)
        {
            var x = IdleBarAnimationSpec.SheenOffsetAt(ms / 1000.0);
            Assert.True(x > previous, $"{ms}ms 时光带未向右推进: {previous} -> {x}");
            previous = x;
        }
    }

    [Fact]
    public void Sheen_CoversTheWholeBar()
    {
        // 光带中心必须真正扫过容器中心，否则肉眼看不到"流动"。
        var centerOfBar = IdleBarAnimationSpec.BarWidth / 2;
        var sawCenter = false;
        for (var ms = 0; ms < 2400; ms += 20)
        {
            var sheenCenter = IdleBarAnimationSpec.SheenOffsetAt(ms / 1000.0)
                + (IdleBarAnimationSpec.SheenWidth / 2);
            if (Math.Abs(sheenCenter - centerOfBar) < 5)
            {
                sawCenter = true;
                break;
            }
        }

        Assert.True(sawCenter, "光带从未扫到容器中心");
    }

    [Fact]
    public void Sheen_LoopsBackToStartAfterOneCycle()
    {
        var start = IdleBarAnimationSpec.SheenOffsetAt(0);
        var afterCycle = IdleBarAnimationSpec.SheenOffsetAt(IdleBarAnimationSpec.SheenDurationSeconds);

        // 一个完整周期后回到起点（RepeatBehavior.Forever 的等价行为）。
        Assert.Equal(start, afterCycle, 6);

        // 半个周期时应在行程中间。
        var half = IdleBarAnimationSpec.SheenOffsetAt(IdleBarAnimationSpec.SheenDurationSeconds / 2);
        var mid = (IdleBarAnimationSpec.SheenStartX + IdleBarAnimationSpec.SheenEndX) / 2;
        Assert.Equal(mid, half, 6);
    }

    [Fact]
    public void Breath_StartsAtMinAndReachesMax()
    {
        Assert.Equal(IdleBarAnimationSpec.BreathMinOpacity, IdleBarAnimationSpec.OpacityAt(0), 6);

        // 单程结束时应达到最亮。
        var peak = IdleBarAnimationSpec.OpacityAt(IdleBarAnimationSpec.BreathDurationSeconds);
        Assert.Equal(IdleBarAnimationSpec.BreathMaxOpacity, peak, 6);
    }

    [Fact]
    public void Breath_ReturnsToMinAfterFullCycle()
    {
        // AutoReverse 走完一个来回（3.2s）应回到最暗。
        var fullCycle = IdleBarAnimationSpec.BreathDurationSeconds * 2;
        var value = IdleBarAnimationSpec.OpacityAt(fullCycle);

        Assert.Equal(IdleBarAnimationSpec.BreathMinOpacity, value, 6);
    }

    [Fact]
    public void Breath_StaysWithinBounds()
    {
        for (var ms = 0; ms <= 6400; ms += 25)
        {
            var a = IdleBarAnimationSpec.OpacityAt(ms / 1000.0);
            Assert.InRange(a, IdleBarAnimationSpec.BreathMinOpacity - 0.001,
                IdleBarAnimationSpec.BreathMaxOpacity + 0.001);
        }
    }

    [Fact]
    public void Breath_IsSinusoidal_NotLinear()
    {
        // 正弦缓动的特征：1/4 周期处的值明显偏离线性插值（0.25）。
        var quarter = IdleBarAnimationSpec.BreathDurationSeconds / 4;
        var eased = IdleBarAnimationSpec.OpacityAt(quarter);

        var range = IdleBarAnimationSpec.BreathMaxOpacity - IdleBarAnimationSpec.BreathMinOpacity;
        var normalized = (eased - IdleBarAnimationSpec.BreathMinOpacity) / range;

        // 线性会是 0.25；正弦缓动在 1/4 处约为 0.146。
        Assert.InRange(normalized, 0.10, 0.20);
    }

    [Fact]
    public void Breath_IsMonotonicWithinOneDirection()
    {
        // 单程内必须持续变亮，不能有抖动。
        var previous = double.MinValue;
        for (var ms = 0; ms <= 1600; ms += 50)
        {
            var a = IdleBarAnimationSpec.OpacityAt(ms / 1000.0);
            Assert.True(a >= previous - 1e-9, $"{ms}ms 时亮度回退: {previous} -> {a}");
            previous = a;
        }
    }

    [Fact]
    public void FlowingAndBreathing_HaveDifferentPeriods()
    {
        // 两个周期刻意不同（2.4s vs 3.2s），合成后不会出现呆板的固定节拍。
        Assert.NotEqual(IdleBarAnimationSpec.SheenDurationSeconds, IdleBarAnimationSpec.BreathDurationSeconds * 2);
    }

    [Fact]
    public void NegativeAndZeroTime_AreSafe()
    {
        // 防御性：时间轴异常回退时不应抛异常或产生 NaN。
        Assert.Equal(IdleBarAnimationSpec.SheenStartX, IdleBarAnimationSpec.SheenOffsetAt(0));
        Assert.Equal(IdleBarAnimationSpec.SheenStartX, IdleBarAnimationSpec.SheenOffsetAt(-1));
        Assert.Equal(IdleBarAnimationSpec.BreathMinOpacity, IdleBarAnimationSpec.OpacityAt(0));
        Assert.Equal(IdleBarAnimationSpec.BreathMinOpacity, IdleBarAnimationSpec.OpacityAt(-1));
    }
}
