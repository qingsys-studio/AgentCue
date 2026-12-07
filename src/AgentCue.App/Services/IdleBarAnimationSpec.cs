namespace AgentCue.App.Services;

/// <summary>
/// 静息态悬浮条的动画参数。
/// <para>
/// 之所以把"时间/位移/透明度"这些纯数值抽出来，是因为 WPF 的 Storyboard 一旦在
/// <c>MainWindow</c> 里硬编码就无法用单元测试断言——而"光带扫过"和"呼吸明暗"
/// 恰恰是最容易被后续重构悄悄改坏的视觉契约。
/// </para>
/// <para>
/// 这里只描述数学，不碰任何 WPF 类型，便于跨项目测试。
/// </para>
/// </summary>
public static class IdleBarAnimationSpec
{
    /// <summary>悬浮条容器宽度（与 MainWindow.xaml 中 IdleBarHost.Width 一致）。</summary>
    public const double BarWidth = 120;

    /// <summary>悬浮条高度。</summary>
    public const double BarHeight = 6;

    /// <summary>流动光带宽度。取容器的一半，形成"窄亮带扫过"而不是整体平移。</summary>
    public const double SheenWidth = 60;

    /// <summary>
    /// 流动起点：光带完全移出容器左侧（故为负的自身宽度）。
    /// 起点在容器外，循环回卷时才不会看到"突然出现"。
    /// </summary>
    public static double SheenStartX => -SheenWidth;

    /// <summary>流动终点：光带完全移出容器右侧。</summary>
    public static double SheenEndX => BarWidth;

    /// <summary>一次完整横扫的周期（秒）。</summary>
    public const double SheenDurationSeconds = 2.4;

    /// <summary>呼吸的最暗值。</summary>
    public const double BreathMinOpacity = 0.55;

    /// <summary>呼吸的最亮值。</summary>
    public const double BreathMaxOpacity = 1.0;

    /// <summary>呼吸单程时长（秒）；往复一次是它的两倍（3.2s）。</summary>
    public const double BreathDurationSeconds = 1.6;

    /// <summary>
    /// 给定时刻的光带横向位移。
    /// 线性推进、到达终点后立即回卷到起点（与 <c>RepeatBehavior.Forever</c> 等价）。
    /// </summary>
    public static double SheenOffsetAt(double seconds)
    {
        if (seconds <= 0)
        {
            return SheenStartX;
        }

        var travel = SheenEndX - SheenStartX;
        var phase = seconds % SheenDurationSeconds;
        return SheenStartX + (travel * phase / SheenDurationSeconds);
    }

    /// <summary>
    /// 给定时刻的整体透明度，按正弦缓动往复（AutoReverse + SineEase 的等价数学）。
    /// 正弦曲线才有"吸气-呼气"的自然感，线性插值会显得机械。
    /// </summary>
    public static double OpacityAt(double seconds)
    {
        if (seconds <= 0)
        {
            return BreathMinOpacity;
        }

        var fullCycle = BreathDurationSeconds * 2;
        var phase = seconds % fullCycle;

        // phase 在前半程正向、后半程逆向，归一化到 [0,1]
        var k = phase <= BreathDurationSeconds
            ? phase / BreathDurationSeconds
            : 2 - (phase / BreathDurationSeconds);

        // EaseInOut 正弦：0.5 - 0.5*cos(pi*k)
        var eased = 0.5 - (0.5 * Math.Cos(Math.PI * k));
        return BreathMinOpacity + ((BreathMaxOpacity - BreathMinOpacity) * eased);
    }
}
