namespace AgentCue.App.Services;

/// <summary>
/// 收起态挂顶胶囊的三态呼吸动画参数。
/// 数值与 <c>MainWindow.xaml</c> 里的三段 Storyboard 一一对应，由单元测试锁死。
/// </summary>
public static class IslandPillAnimationSpec
{
    public const string ActionRequiredMainColor = "#FF9F1C";
    public const string ActionRequiredCoreColor = "#FFD166";
    public const string CompletedMainColor = "#00F5D4";
    public const string CompletedGlowColor = "#00C2FF";
    public const string RunningMainColor = "#38BDF8";
    public const string RunningSoftColor = "#7DD3FC";

    public const string ActionRequiredStoryboardKey = "PillBreatheActionRequired";
    public const string CompletedStoryboardKey = "PillBreatheCompleted";
    public const string RunningStoryboardKey = "PillBreatheRunning";

    // ---- ActionRequired：1.4s，强呼吸 ----
    public const double ActionRequiredBlurMin = 8;
    public const double ActionRequiredBlurMax = 22;
    public const double ActionRequiredGlowOpacityMin = 0.40;
    public const double ActionRequiredGlowOpacityMax = 0.95;
    public const double ActionRequiredCycleSeconds = 1.4;
    public const double ActionRequiredDotScaleMin = 1.0;
    public const double ActionRequiredDotScaleMax = 1.35;
    public const double ActionRequiredHaloScaleMin = 1.0;
    public const double ActionRequiredHaloScaleMax = 2.1;
    public const double ActionRequiredHaloOpacityMax = 0.85;
    public const double ActionRequiredHaloOpacityMin = 0;
    public const double ActionRequiredInnerOpacityMin = 0.10;
    public const double ActionRequiredInnerOpacityMax = 0.26;

    // ---- Completed：1.8s，中等呼吸 + 轻微光点脉冲 ----
    public const double CompletedBlurMin = 6;
    public const double CompletedBlurMax = 18;
    public const double CompletedGlowOpacityMin = 0.35;
    public const double CompletedGlowOpacityMax = 0.85;
    public const double CompletedCycleSeconds = 1.8;
    public const double CompletedDotScaleMin = 1.0;
    public const double CompletedDotScaleMax = 1.15;
    public const double CompletedHaloScaleMin = 1.0;
    public const double CompletedHaloScaleMax = 1.45;
    public const double CompletedHaloOpacityMax = 0.40;
    public const double CompletedHaloOpacityMin = 0;
    public const double CompletedInnerOpacityMin = 0.08;
    public const double CompletedInnerOpacityMax = 0.20;

    // ---- Running：2.4s，克制微呼吸，无强闪烁 ----
    public const double RunningBlurMin = 4;
    public const double RunningBlurMax = 11;
    public const double RunningGlowOpacityMin = 0.20;
    public const double RunningGlowOpacityMax = 0.48;
    public const double RunningCycleSeconds = 2.4;
    public const double RunningDotScaleMin = 1.0;
    public const double RunningDotScaleMax = 1.06;
    public const double RunningHaloScaleMin = 1.0;
    public const double RunningHaloScaleMax = 1.2;
    public const double RunningHaloOpacityMax = 0.18;
    public const double RunningHaloOpacityMin = 0;
    public const double RunningInnerOpacityMin = 0.04;
    public const double RunningInnerOpacityMax = 0.12;
}
