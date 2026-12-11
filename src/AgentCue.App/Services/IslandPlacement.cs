namespace AgentCue.App.Services;

/// <summary>
/// 灵动岛拖拽与落点的纯计算：阈值、虚拟屏幕钳制、顶部吸附、坐标是否仍在某块显示器上。
/// 不读系统参数，方便测试注入任意屏幕矩形。
/// </summary>
public static class IslandPlacement
{
    /// <summary>与 Windows 默认拖拽阈值一致：任一轴超过 4px 才算拖动，避免误触按钮。</summary>
    public const double DragThresholdPixels = 4;

    /// <summary>靠近显示器顶边这个距离以内时吸附到该顶边。</summary>
    public const double TopSnapPixels = 12;

    /// <summary>鼠标进入收起态后延迟展开，避免擦过顶部时闪一下。</summary>
    public const int HoverExpandDelayMilliseconds = 120;

    /// <summary>鼠标离开后延迟收起，避免在气泡边缘抖动。</summary>
    public const int HoverCollapseDelayMilliseconds = 250;

    public readonly record struct Bounds(double Left, double Top, double Width, double Height);

    public static bool ExceedsDragThreshold(double deltaX, double deltaY)
    {
        return Math.Abs(deltaX) >= DragThresholdPixels || Math.Abs(deltaY) >= DragThresholdPixels;
    }

    /// <summary>把窗口限制在虚拟屏幕矩形内，避免拖出所有显示器。</summary>
    public static (double Left, double Top) Clamp(
        double left,
        double top,
        double width,
        double height,
        Bounds virtualScreen)
    {
        var windowWidth = Math.Max(0, width);
        var windowHeight = Math.Max(0, height);
        var minLeft = virtualScreen.Left;
        var minTop = virtualScreen.Top;
        var maxLeft = virtualScreen.Left + Math.Max(0, virtualScreen.Width - windowWidth);
        var maxTop = virtualScreen.Top + Math.Max(0, virtualScreen.Height - windowHeight);
        if (maxLeft < minLeft)
        {
            maxLeft = minLeft;
        }

        if (maxTop < minTop)
        {
            maxTop = minTop;
        }

        return (Math.Clamp(left, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop));
    }

    /// <summary>靠近任意显示器顶边时吸到那条边上，否则保持原值。</summary>
    public static double SnapToMonitorTop(double top, IReadOnlyList<double> monitorTops)
    {
        ArgumentNullException.ThrowIfNull(monitorTops);
        foreach (var edge in monitorTops)
        {
            if (Math.Abs(top - edge) <= TopSnapPixels)
            {
                return edge;
            }
        }

        return top;
    }

    /// <summary>先吸附顶边，再钳制到虚拟屏幕内。</summary>
    public static (double Left, double Top) Place(
        double left,
        double top,
        double width,
        double height,
        Bounds virtualScreen,
        IReadOnlyList<double> monitorTops)
    {
        var snapped = SnapToMonitorTop(top, monitorTops);
        return Clamp(left, snapped, width, height, virtualScreen);
    }

    /// <summary>
    /// 窗口左上角内侧一点是否落在某块显示器里。
    /// 外接屏拔掉后，旧坐标落在空白处就应回退到主屏顶部居中。
    /// </summary>
    public static bool OriginOnAnyMonitor(double left, double top, IReadOnlyList<Bounds> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        const double inset = 8;
        var x = left + inset;
        var y = top + inset;
        foreach (var monitor in monitors)
        {
            if (x >= monitor.Left
                && x < monitor.Left + monitor.Width
                && y >= monitor.Top
                && y < monitor.Top + monitor.Height)
            {
                return true;
            }
        }

        return false;
    }
}
