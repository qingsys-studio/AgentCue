namespace AgentCue.App.Services;

/// <summary>
/// 收起态挂顶胶囊的三层联动呼吸动画参数。
/// <para>
/// 与 <see cref="IdleBarAnimationSpec"/> 同样只描述"数值契约"，不碰任何 WPF 类型，
/// 便于跨项目单测。这样"发光呼吸幅度""光点脉冲倍数""光晕透明度区间"
/// 这些视觉契约被后续重构悄悄改坏时能被测试抓到。
/// </para>
/// <para>
/// 三层含义：
/// <list type="number">
///   <item>外框发光呼吸：<c>DropShadowEffect</c> 的 BlurRadius 与 Opacity；</item>
///   <item>状态光点脉冲 + 扩散光环：ScaleTransform 与光环淡出；</item>
///   <item>胶囊内底色呼吸光晕：微光层 Opacity。</item>
/// </list>
/// </para>
/// </summary>
public static class IslandPillAnimationSpec
{
    /// <summary>① 外框发光的最弱模糊半径。</summary>
    public const double GlowBlurMin = 8;

    /// <summary>① 外框发光的最强模糊半径。</summary>
    public const double GlowBlurMax = 22;

    /// <summary>① 外框发光的最弱不透明度。</summary>
    public const double GlowOpacityMin = 0.35;

    /// <summary>① 外框发光的最强不透明度。</summary>
    public const double GlowOpacityMax = 0.95;

    /// <summary>② 状态光点的最小脉冲倍数（静止值）。</summary>
    public const double DotScaleMin = 1.0;

    /// <summary>② 状态光点的最大脉冲倍数。</summary>
    public const double DotScaleMax = 1.35;

    /// <summary>② 扩散光环的起始倍数。</summary>
    public const double HaloScaleMin = 1.0;

    /// <summary>② 扩散光环的终止倍数（放大后淡出）。</summary>
    public const double HaloScaleMax = 2.1;

    /// <summary>② 扩散光环的起始不透明度。</summary>
    public const double HaloOpacityMin = 0;

    /// <summary>② 扩散光环的初始不透明度（随后淡出到 <see cref="HaloOpacityMin"/>）。</summary>
    public const double HaloOpacityMax = 0.85;

    /// <summary>③ 内底色光晕的最弱不透明度。</summary>
    public const double InnerGlowOpacityMin = 0.08;

    /// <summary>③ 内底色光晕的最强不透明度。</summary>
    public const double InnerGlowOpacityMax = 0.24;

    /// <summary>
    /// ①③ 呼吸单程时长（秒）。往复一次为两倍 = 1.5s，即需求的 1.5s 呼吸周期。
    /// </summary>
    public const double BreathHalfCycleSeconds = 0.75;

    /// <summary>完整呼吸周期（秒）：往复一次 1.5s。</summary>
    public static double BreathFullCycleSeconds => BreathHalfCycleSeconds * 2;

    /// <summary>② 扩散光环单次扩散时长（秒）。</summary>
    public const double HaloDurationSeconds = 1.5;

    /// <summary>待确认态主色（高饱和警示琥珀橙）。</summary>
    public const string ActionRequiredMainColor = "#FF9F1C";

    /// <summary>待确认态核心亮色。</summary>
    public const string ActionRequiredCoreColor = "#FFD166";

    /// <summary>完成态主色（高亮度电光青）。</summary>
    public const string CompletedMainColor = "#00F5D4";

    /// <summary>完成态发光色。</summary>
    public const string CompletedGlowColor = "#00C2FF";
}
