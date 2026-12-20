using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace AgentCue.App.Services;

/// <summary>
/// 实际生效的窗口材质路径。降级链固定为
/// <see cref="DwmAcrylic"/> → <see cref="AccentAcrylic"/> → <see cref="AccentBlur"/> → <see cref="None"/>。
/// </summary>
public enum WindowBackdropKind
{
    /// <summary>不做原生模糊：由 XAML 用高不透明深色实底兜底。</summary>
    None = 0,

    /// <summary>Win11 22H2+ 的 <c>DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW</c>（Acrylic）。</summary>
    DwmAcrylic = 1,

    /// <summary><c>SetWindowCompositionAttribute</c> 的 <c>ACCENT_ENABLE_ACRYLICBLURBEHIND</c>。</summary>
    AccentAcrylic = 2,

    /// <summary><c>SetWindowCompositionAttribute</c> 的 <c>ACCENT_ENABLE_BLURBEHIND</c>（Win10 1803+ 兜底）。</summary>
    AccentBlur = 3
}

/// <summary>
/// 决定材质路径所需的全部外部环境。抽成值对象是为了让判定逻辑可以脱离 P/Invoke 单测。
/// </summary>
public readonly record struct WindowBackdropEnvironment(
    int OsBuild,
    bool TransparencyEnabled,
    bool DwmCompositionEnabled);

/// <summary>
/// 主悬浮窗的原生材质宿主：集中所有 DWM / 未文档化 API 的 P/Invoke 与降级判定。
/// <para>
/// 设计约束：
/// <list type="bullet">
///   <item>绝不抛异常。任意 API 缺失、返回非零 HRESULT、注册表读不到，都静默降级到不透明实底。</item>
///   <item>判定逻辑（<see cref="Decide"/>）是纯函数，可单测；副作用全部集中在 <see cref="Apply"/>。</item>
///   <item>提供环境变量开关，方便实机 A/B 与随时回退，无需重新编译：
///     <c>AGENTCUE_GLASS=0</c> 整体关闭玻璃；<c>AGENTCUE_GLASS_MODE=none|dwm|accent|blur</c> 强制指定路径。</item>
/// </list>
/// </para>
/// </summary>
public static class WindowBackdropHelper
{
    /// <summary>Win10 1803 起支持 <c>ACCENT_ENABLE_BLURBEHIND</c>。</summary>
    public const int BuildWindows10Blur = 17763;

    /// <summary>Win11 首个正式版本；起可用 <c>ACCENT_ENABLE_ACRYLICBLURBEHIND</c>。</summary>
    public const int BuildWindows11 = 22000;

    /// <summary>Win11 22H2 起提供 <c>DWMWA_SYSTEMBACKDROP_TYPE</c>。</summary>
    public const int BuildWindows11SystemBackdrop = 22621;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmWindowCornerRound = 2;

    /// <summary><c>DWMWCP_DONOTROUND</c>：不裁圆角，交给 XAML 自己的圆角。</summary>
    private const int DwmWindowCornerDoNotRound = 1;

    /// <summary>
    /// 低于这个高度/宽度时禁用 DWM 原生圆角。
    /// <para>
    /// 原因：Win11 的原生圆角半径是固定的（本机实测约 8px，不随窗口尺寸缩放）。
    /// 静息条只有 120×6，8px 圆角会把整条两端直接切掉——实测内容占比只剩 94.4%，
    /// 两侧边缘露出背景色。细条必须走 DONOTROUND，由 XAML 的 3px 圆角接管。
    /// </para>
    /// </summary>
    private const double MinSizeForNativeRounding = 24;

    /// <summary><c>DWMWA_COLOR_NONE</c>：去掉系统默认的灰色 1px 边框，改由 XAML 内层高光描边接管。</summary>
    private const uint DwmColorNone = 0xFFFFFFFE;

    /// <summary><c>DWMSBT_TRANSIENTWINDOW</c>：Acrylic 材质。</summary>
    private const int DwmsbtTransientWindow = 3;

    private const int WcaAccentPolicy = 19;
    private const int AccentEnableBlurBehind = 3;
    private const int AccentEnableAcrylicBlurBehind = 4;

    /// <summary>降级实底：约 94% 不透明的深冷炭黑。</summary>
    public static readonly Color FallbackColor = Color.FromArgb(0xF0, 0x16, 0x18, 0x1D);

    private static readonly SolidColorBrush FallbackBrush = CreateFrozen(FallbackColor);

    /// <summary>总开关。默认开启；<c>AGENTCUE_GLASS=0</c> 时直接走不透明实底。</summary>
    public static bool IsEnabled { get; set; } = ReadSwitch("AGENTCUE_GLASS", defaultValue: true);

    /// <summary>强制指定材质路径（调试用）。<see cref="WindowBackdropKind.None"/> 表示按环境自动判定。</summary>
    public static WindowBackdropKind ForcedKind { get; set; } = ParseKind(Environment.GetEnvironmentVariable("AGENTCUE_GLASS_MODE"));

    /// <summary>最近一次 <see cref="Apply"/> 实际生效的路径。</summary>
    public static WindowBackdropKind LastAppliedKind { get; private set; } = WindowBackdropKind.None;

    /// <summary>最近一次判定读到的系统版本号（十进制 Build），用于实机核对。</summary>
    public static int LastOsBuild { get; private set; }

    /// <summary>当前窗口是否真的拿到了原生模糊。为 <c>false</c> 时 XAML 应使用不透明兜底色。</summary>
    public static bool UsesNativeBlur => LastAppliedKind != WindowBackdropKind.None;

    /// <summary>
    /// 纯逻辑判定：在给定环境下应尝试哪条模糊路径。
    /// 用户关掉"透明效果"时直接放弃模糊——此时 DWM 会把 Acrylic 渲染成发灰的实底，比不用还难看。
    /// <para>
    /// 为什么 Win11 也优先走未文档化的 Accent 路径：本机实测（Build 28000）对
    /// <c>DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW</c> 的调用返回 S_OK，
    /// 但实际渲染是**不透明灰**——同一块窗口压在白底与黑底上亮度都是 84.0，背景明暗完全透不上来。
    /// 换成 <c>SetWindowCompositionAttribute</c> 的 <c>ACCENT_ENABLE_ACRYLICBLURBEHIND</c> 后
    /// 白/黑两侧亮度分别为 11.8 / 2.7，才是真正的实时模糊。
    /// 因此默认走 Accent；DWM 路径保留为可切换选项（<c>AGENTCUE_GLASS_MODE=dwm</c>）。
    /// </para>
    /// </summary>
    public static WindowBackdropKind Decide(WindowBackdropEnvironment environment)
    {
        if (!environment.TransparencyEnabled || !environment.DwmCompositionEnabled)
        {
            return WindowBackdropKind.None;
        }

        if (environment.OsBuild >= BuildWindows11)
        {
            return WindowBackdropKind.AccentAcrylic;
        }

        if (environment.OsBuild >= BuildWindows10Blur)
        {
            // Win10 的 Acrylic 在拖动时有严重掉帧，已知问题；这里只用更轻的 BlurBehind。
            return WindowBackdropKind.AccentBlur;
        }

        return WindowBackdropKind.None;
    }

    /// <summary>读取真实环境（注册表 + DWM + OS Build），任何一项读失败都按"可用"处理。</summary>
    public static WindowBackdropEnvironment ReadEnvironment()
    {
        return new WindowBackdropEnvironment(
            Environment.OSVersion.Version.Build,
            ReadTransparencyEnabled(),
            ReadDwmCompositionEnabled());
    }

    /// <summary>
    /// 给窗口挂上材质宿主。返回值等价于 <see cref="UsesNativeBlur"/>。
    /// 无论成功与否，窗口的 <see cref="Window.Background"/> 都会被设置成与结果匹配的颜色，
    /// 调用方只需据此切换 XAML 里的 Tint 画刷。
    /// </summary>
    public static bool Apply(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        LastAppliedKind = WindowBackdropKind.None;
        LastOsBuild = Environment.OSVersion.Version.Build;

        if (!IsEnabled)
        {
            ApplyOpaqueFallback(window);
            return false;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            ApplyOpaqueFallback(window);
            return false;
        }

        var kind = ForcedKind != WindowBackdropKind.None ? ForcedKind : Decide(ReadEnvironment());
        if (kind == WindowBackdropKind.None)
        {
            ApplyOpaqueFallback(window);
            return false;
        }

        try
        {
            if (!TryPrepareGlassHost(window, hwnd))
            {
                ApplyOpaqueFallback(window);
                return false;
            }

            // 这两项只是观感修正，失败不影响可用性，因此不参与降级判定。
            TryApplyDarkMode(hwnd);
            TryApplyRoundedCorners(hwnd, window);

            if (kind == WindowBackdropKind.DwmAcrylic && !TryApplySystemBackdrop(hwnd))
            {
                // 22H2 的属性在部分预览版/精简系统上会被拒，退到未文档化的 Accent 路径。
                kind = WindowBackdropKind.AccentAcrylic;
            }

            if (kind == WindowBackdropKind.AccentAcrylic
                && !TryApplyAccentPolicy(hwnd, AccentEnableAcrylicBlurBehind))
            {
                kind = WindowBackdropKind.AccentBlur;
            }

            if (kind == WindowBackdropKind.AccentBlur
                && !TryApplyAccentPolicy(hwnd, AccentEnableBlurBehind))
            {
                kind = WindowBackdropKind.None;
            }

            if (kind == WindowBackdropKind.None)
            {
                ApplyOpaqueFallback(window);
                return false;
            }

            LastAppliedKind = kind;
            return true;
        }
        catch (Exception)
        {
            // 任何 P/Invoke 意外都只降级，绝不让悬浮窗起不来。
            ApplyOpaqueFallback(window);
            return false;
        }
    }

    /// <summary>
    /// 窗口尺寸变化后重新评估原生圆角。
    /// 静息条（120×6）与胶囊/展开面板的尺寸差异极大，圆角策略必须跟着变：
    /// 细条禁用原生圆角，否则两端会被固定 8px 的圆弧整块切掉。
    /// </summary>
    public static void RefreshCorners(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            TryApplyRoundedCorners(hwnd, window);
        }
        catch (Exception)
        {
            // 圆角只是观感修正，失败不影响可用性。
        }
    }

    /// <summary>
    /// 玻璃宿主准备：整窗透明 + 把 DWM 玻璃帧铺满客户区。
    /// <para>
    /// <c>DwmExtendFrameIntoClientArea(-1)</c> 是让 Acrylic 覆盖整个客户区的前提；
    /// 同时必须把 <c>HwndTarget.BackgroundColor</c> 置为透明，否则 WPF 会用不透明底把玻璃盖死。
    /// </para>
    /// </summary>
    private static bool TryPrepareGlassHost(Window window, IntPtr hwnd)
    {
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) != 0)
        {
            return false;
        }

        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: not null } source)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }

        window.Background = Brushes.Transparent;
        return true;
    }

    /// <summary>
    /// 降级：不铺玻璃，改用不透明深色底 + 系统圆角。
    /// 此时圆角由 DWM 裁切，因此窗口背景必须是不透明的，否则四角会露出黑边。
    /// </summary>
    private static void ApplyOpaqueFallback(Window window)
    {
        try
        {
            window.Background = FallbackBrush;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                TryApplyRoundedCorners(hwnd, window);
            }
        }
        catch (Exception)
        {
            // 连兜底都失败时保持 WPF 默认背景，界面仍可用。
        }
    }

    private static void TryApplyDarkMode(IntPtr hwnd)
    {
        try
        {
            var enabled = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch (Exception)
        {
            // 旧系统没有这个属性：忽略。
        }
    }

    /// <summary>
    /// 系统圆角 + 去掉默认灰框。失败不致命——最坏情况是方角加一条系统边框。
    /// <para>
    /// 尺寸过小的窗口（静息条 120×6）不启用原生圆角：DWM 的圆角半径是固定约 8px，
    /// 会把细条两端整块切掉并露出背景。此时改用 <c>DWMWCP_DONOTROUND</c>，
    /// 圆角完全交给 XAML 的 <c>CornerRadius</c>，视觉更干净。
    /// </para>
    /// </summary>
    private static void TryApplyRoundedCorners(IntPtr hwnd, Window window)
    {
        try
        {
            if (Environment.OSVersion.Version.Build < BuildWindows11)
            {
                return;
            }

            var width = window.ActualWidth;
            var height = window.ActualHeight;
            var useNativeRounding = !(width > 0 && height > 0)
                || (width >= MinSizeForNativeRounding && height >= MinSizeForNativeRounding);

            var preference = useNativeRounding ? DwmWindowCornerRound : DwmWindowCornerDoNotRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));

            var border = unchecked((int)DwmColorNone);
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        catch (Exception)
        {
        }
    }

    private static bool TryApplySystemBackdrop(IntPtr hwnd)
    {
        try
        {
            if (Environment.OSVersion.Version.Build < BuildWindows11SystemBackdrop)
            {
                return false;
            }

            var backdrop = DwmsbtTransientWindow;
            return DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryApplyAccentPolicy(IntPtr hwnd, int accentState)
    {
        var size = Marshal.SizeOf<AccentPolicy>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var policy = new AccentPolicy
            {
                AccentState = accentState,

                // 2 = 让 DWM 在窗口边缘画一圈 1px 高光，与 XAML 的 Rim Light 叠加更接近苹果玻璃。
                AccentFlags = 2,

                // AABBGGRR 字节序。这里刻意给 0：模糊强度与色调全部交给 XAML 的 Tint 控制，
                // 否则会出现"系统色调 + 应用色调"双重叠加，暗色主题下偏蓝。
                GradientColor = 0,
                AnimationId = 0
            };

            Marshal.StructureToPtr(policy, buffer, fDeleteOld: false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                Data = buffer,
                SizeOfData = size
            };

            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool ReadTransparencyEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("EnableTransparency");

            // 键或值不存在时按"开启"处理：绝大多数机器默认是 1，误判成关闭会白白丢掉毛玻璃。
            return value is not int flag || flag != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool ReadDwmCompositionEnabled()
    {
        try
        {
            return DwmIsCompositionEnabled(out var enabled) == 0 && enabled;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool ReadSwitch(string name, bool defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "false" or "off" or "no" => false,
            "1" or "true" or "on" or "yes" => true,
            _ => defaultValue
        };
    }

    private static WindowBackdropKind ParseKind(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "dwm" or "acrylic" or "systembackdrop" => WindowBackdropKind.DwmAcrylic,
            "accent" or "accentacrylic" => WindowBackdropKind.AccentAcrylic,
            "blur" or "blurbehind" => WindowBackdropKind.AccentBlur,
            _ => WindowBackdropKind.None
        };
    }

    private static SolidColorBrush CreateFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled(out bool enabled);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);
}
