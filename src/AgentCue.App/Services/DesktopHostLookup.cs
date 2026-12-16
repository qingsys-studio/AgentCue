using AgentCue.Collectors.Notifications;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// 用可见顶层窗口给通知通道补宿主句柄。枚举失败时返回空，不阻断上岛。
/// </summary>
internal static class DesktopHostLookup
{
    public static DesktopHostWindow? Locate(string sourceId)
    {
        try
        {
            var foreground = HwndWindowActivator.TryGetForegroundWindow();
            var windows = WorkspaceWindowActivator.ListVisibleWindows();
            var hit = WorkspaceWindowActivator.SelectClientHost(windows, sourceId, null, foreground);
            if (hit is not { } window || window.Hwnd == IntPtr.Zero)
            {
                return null;
            }

            return new DesktopHostWindow(window.Hwnd.ToInt64(), window.ProcessName, window.Title);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
