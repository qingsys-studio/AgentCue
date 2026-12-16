namespace AgentCue.Collectors.Notifications;

/// <summary>桌面客户端当前可见主窗口。句柄用十进制数字，避免把 Win32 类型带进采集层。</summary>
public readonly record struct DesktopHostWindow(long Hwnd, string ProcessName, string Title);

/// <summary>按来源查找最靠前的可见主窗口。测试注入假窗口，生产环境由应用层接 Win32 枚举。</summary>
public delegate DesktopHostWindow? DesktopHostLocator(string sourceId);
