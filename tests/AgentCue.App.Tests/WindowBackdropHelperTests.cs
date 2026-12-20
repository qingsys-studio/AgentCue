using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 毛玻璃降级判定的纯逻辑测试。
/// <para>
/// 这里刻意<em>不</em>调用 <see cref="WindowBackdropHelper.Apply"/>、也不读注册表：
/// 只校验 <see cref="WindowBackdropHelper.Decide"/> 这条纯函数的分支，
/// 因此不会碰任何真实用户目录或窗口句柄。
/// </para>
/// </summary>
public class WindowBackdropHelperTests
{
    private static WindowBackdropEnvironment Environment(int build, bool transparency = true, bool composition = true)
    {
        return new WindowBackdropEnvironment(build, transparency, composition);
    }

    [Theory]
    [InlineData(19045)] // Win10 22H2
    [InlineData(22621)] // Win11 22H2
    [InlineData(28000)] // 本机实测版本
    public void Decide_WhenUserDisabledTransparency_SkipsBlur(int build)
    {
        // 用户关掉"透明效果"时，DWM 会把 Acrylic 渲染成发灰实底，比不用还难看。
        Assert.Equal(
            WindowBackdropKind.None,
            WindowBackdropHelper.Decide(Environment(build, transparency: false)));
    }

    [Fact]
    public void Decide_WhenDwmCompositionDisabled_SkipsBlur()
    {
        Assert.Equal(
            WindowBackdropKind.None,
            WindowBackdropHelper.Decide(Environment(22621, composition: false)));
    }

    [Theory]
    [InlineData(10240)] // Win10 1507：没有 BlurBehind
    [InlineData(17134)] // Win10 1803 之前
    public void Decide_BelowWindows10BlurBaseline_ReturnsNone(int build)
    {
        Assert.Equal(WindowBackdropKind.None, WindowBackdropHelper.Decide(Environment(build)));
    }

    [Theory]
    [InlineData(17763)] // Win10 1809
    [InlineData(19045)]
    public void Decide_Windows10_UsesBlurBehind(int build)
    {
        // Win10 的 Acrylic 拖动时掉帧严重，只用更轻的 BlurBehind。
        Assert.Equal(WindowBackdropKind.AccentBlur, WindowBackdropHelper.Decide(Environment(build)));
    }

    [Theory]
    [InlineData(22000)] // Win11 21H2
    [InlineData(22621)] // Win11 22H2
    [InlineData(28000)] // 本机实测版本
    public void Decide_Windows11_UsesAccentAcrylic_NotDwmSystemBackdrop(int build)
    {
        // 关键回归：本机实测 DWMWA_SYSTEMBACKDROP_TYPE=DWMSBT_TRANSIENTWINDOW 虽然返回 S_OK，
        // 但实际渲染是不透明灰——同一窗口压在白底与黑底上亮度都是 84.0，背景明暗完全透不上来。
        // 换成 ACCENT_ENABLE_ACRYLICBLURBEHIND 后白/黑两侧为 11.8 / 2.7，才是真模糊。
        // 因此 Win11 必须走 Accent 路径；若有人把它"优化"回 DWM 路径，这条测试会拦住。
        var kind = WindowBackdropHelper.Decide(Environment(build));

        Assert.Equal(WindowBackdropKind.AccentAcrylic, kind);
        Assert.NotEqual(WindowBackdropKind.DwmAcrylic, kind);
    }

    [Fact]
    public void UsesNativeBlur_IsFalseByDefault()
    {
        // 尚未 Apply 时不得谎称有模糊，否则 XAML 会用半透 Tint 导致白底穿透。
        Assert.False(WindowBackdropHelper.UsesNativeBlur);
    }

    [Fact]
    public void FallbackColor_IsNearlyOpaqueDark()
    {
        // 降级实底必须足够不透明，否则白底网页的黑字会透上来糊成一片。
        var color = WindowBackdropHelper.FallbackColor;

        Assert.True(color.A >= 0xE0, $"降级实底 alpha 过低: {color.A:X2}");
        Assert.True(color.R < 0x40 && color.G < 0x40 && color.B < 0x40, "降级实底应为深冷炭黑");
    }

    [Fact]
    public void BuildThresholds_AreOrdered()
    {
        // 阈值顺序写错会让 Win10 误判成 Win11，进而调用不存在的属性。
        Assert.True(WindowBackdropHelper.BuildWindows10Blur < WindowBackdropHelper.BuildWindows11);
        Assert.True(WindowBackdropHelper.BuildWindows11 <= WindowBackdropHelper.BuildWindows11SystemBackdrop);
    }
}
