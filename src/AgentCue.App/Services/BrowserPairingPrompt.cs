using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentCue.Collectors.Http;

namespace AgentCue.App.Services;

/// <summary>
/// 浏览器扩展一键配对的确认提示。
/// <para>
/// 用纯代码构建一个极简模态窗（不新增 XAML 文件，避免影响既有窗口的布局契约）。
/// 只问一件事：是否允许这个扩展接入。默认按钮是「拒绝」——
/// 用户误按回车时不会把令牌交给来历不明的扩展。
/// </para>
/// <para>
/// 所有 UI 操作都调度到 WPF 主线程；调用方（HTTP 线程）同步等待结果，
/// 由采集器侧的 30 秒超时兜底，超时即视为拒绝。
/// </para>
/// </summary>
public sealed class BrowserPairingPrompt : IBrowserPairingPrompt
{
    private readonly Func<string, bool> _confirmOnUiThread;

    public BrowserPairingPrompt()
        : this(ShowDialogOnUiThread)
    {
    }

    /// <summary>测试注入用：直接决定放行与否，不弹窗。</summary>
    public BrowserPairingPrompt(Func<string, bool> confirmOnUiThread)
    {
        ArgumentNullException.ThrowIfNull(confirmOnUiThread);
        _confirmOnUiThread = confirmOnUiThread;
    }

    public Task<bool> ConfirmAsync(string extensionOrigin, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            // 没有 WPF 应用（例如子命令进程）时无法询问用户，按拒绝处理。
            return Task.FromResult(false);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                tcs.TrySetResult(_confirmOnUiThread(extensionOrigin));
            }
            catch (Exception)
            {
                tcs.TrySetResult(false);
            }
        }));

        return tcs.Task;
    }

    private static bool ShowDialogOnUiThread(string extensionOrigin)
    {
        var window = new Window
        {
            Title = "AgentCue",
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStyle = WindowStyle.ToolWindow,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = true,
            Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(0xFB, 0xFC, 0xFF))
        };

        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 16), Width = 320 };

        panel.Children.Add(new TextBlock
        {
            Text = "检测到浏览器扩展请求接入",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1F)),
            TextWrapping = TextWrapping.Wrap
        });

        panel.Children.Add(new TextBlock
        {
            Text = "是否允许它向 AgentCue 推送网页任务状态？\n允许后该扩展会保存本地令牌，之后不再询问。",
            FontSize = 11.5,
            Margin = new Thickness(0, 8, 0, 10),
            Foreground = new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)),
            TextWrapping = TextWrapping.Wrap
        });

        panel.Children.Add(new TextBlock
        {
            Text = extensionOrigin,
            FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 14),
            Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var deny = new Button
        {
            Content = "拒绝",
            MinWidth = 72,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        deny.Click += (_, _) => window.DialogResult = false;

        var allow = new Button
        {
            Content = "允许",
            MinWidth = 72,
            Padding = new Thickness(12, 4, 12, 4),
            IsDefault = false
        };
        allow.Click += (_, _) => window.DialogResult = true;

        buttons.Children.Add(deny);
        buttons.Children.Add(allow);
        panel.Children.Add(buttons);

        window.Content = panel;

        // 默认焦点放在「拒绝」上：误按回车不会授权。
        window.Loaded += (_, _) => deny.Focus();

        return window.ShowDialog() == true;
    }
}
