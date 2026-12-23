using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using AgentCue.App.Services;
using AgentCue.Core.Diagnostics;

namespace AgentCue.App.Views;

/// <summary>
/// 浏览器扩展安装引导窗。
/// <para>
/// 面向普通用户，目标只有一个：让他在一分钟内把扩展装上并确认连通。
/// 因此每个可能卡住的环节都给了一键操作（复制路径、打开文件夹、复制扩展页地址），
/// 而不是让用户自己拼路径。
/// </para>
/// <para>
/// 本窗不修改任何浏览器配置，也不写入 <c>%USERPROFILE%</c> 下的任何文件；
/// 唯一会落盘的只有"下次不再自动弹出"这一个偏好项，由宿主通过回调保存。
/// </para>
/// </summary>
public partial class BrowserExtensionGuideWindow : Window
{
    /// <summary>Chrome（及基于 Chromium 的比特浏览器）的扩展管理页地址。</summary>
    public const string ChromeExtensionsUri = "chrome://extensions";

    /// <summary>Edge 的扩展管理页地址。</summary>
    public const string EdgeExtensionsUri = "edge://extensions";

    private readonly LocalizationService _l10n;
    private readonly Action<bool>? _persistDismissed;
    private readonly Func<bool?>? _probeConnected;
    private bool _suppressDismissHandler;

    /// <param name="extensionDirectory">扩展展开后的真实路径。</param>
    /// <param name="localization">本地化服务。</param>
    /// <param name="dismissed">当前是否已勾选"下次不再自动弹出"。</param>
    /// <param name="persistDismissed">勾选变化时的落盘回调。</param>
    /// <param name="probeConnected">
    /// 探测扩展是否已连接。返回 <c>null</c> 表示无法判断（例如采集器未启动）。
    /// </param>
    public BrowserExtensionGuideWindow(
        string extensionDirectory,
        LocalizationService? localization = null,
        bool dismissed = false,
        Action<bool>? persistDismissed = null,
        Func<bool?>? probeConnected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionDirectory);
        InitializeComponent();

        ExtensionDirectory = Path.GetFullPath(extensionDirectory);
        _l10n = localization ?? LocalizationService.Current;
        _persistDismissed = persistDismissed;
        _probeConnected = probeConnected;

        // 初始化勾选态时不触发落盘回调，否则仅打开窗口就会写配置。
        _suppressDismissHandler = true;
        DontAskAgainCheck.IsChecked = dismissed;
        _suppressDismissHandler = false;

        _l10n.LanguageChanged += OnLanguageChanged;
        ApplyText();
        RefreshConnectionStatus();
    }

    /// <summary>扩展展开目录（只读，供测试与外部查询）。</summary>
    public string ExtensionDirectory { get; }

    /// <summary>当前是否勾选"下次不再自动弹出"。</summary>
    public bool DontAskAgain => DontAskAgainCheck.IsChecked == true;

    protected override void OnClosed(EventArgs e)
    {
        _l10n.LanguageChanged -= OnLanguageChanged;
        base.OnClosed(e);
    }

    /// <summary>按当前语言重建全部文案。</summary>
    internal void ApplyText()
    {
        var l10n = _l10n;

        Title = l10n.Get("ExtGuide.WindowTitle");
        HeadlineText.Text = l10n.Get("ExtGuide.Headline");
        PrivacyText.Text = l10n.Get("ExtGuide.Privacy");
        CapabilityText.Text = l10n.Get("ExtGuide.Capability");

        PathHeadingText.Text = l10n.Get("ExtGuide.PathHeading");
        PathHintText.Text = l10n.Get("ExtGuide.PathHint");
        PathBox.Text = ExtensionDirectory;

        CopyPathButton.Content = l10n.Get("ExtGuide.CopyPath");
        OpenFolderButton.Content = l10n.Get("ExtGuide.OpenFolder");

        StepsHeadingText.Text = l10n.Get("ExtGuide.StepsHeading");
        Step1Text.Text = l10n.Get("ExtGuide.Step1");
        Step2Text.Text = l10n.Get("ExtGuide.Step2");
        Step3Text.Text = l10n.Get("ExtGuide.Step3");

        CopyChromeButton.Content = l10n.Get("ExtGuide.CopyChrome");
        CopyEdgeButton.Content = l10n.Get("ExtGuide.CopyEdge");

        DontAskAgainCheck.Content = l10n.Get("ExtGuide.DontAskAgain");
        DoneButton.Content = l10n.Get("ExtGuide.Done");
        FooterText.Text = l10n.Get("ExtGuide.Footer");

        RefreshConnectionStatus();
    }

    /// <summary>刷新连接状态提示。未连接时给灰色说明，已连接时变绿。</summary>
    internal void RefreshConnectionStatus()
    {
        var connected = _probeConnected?.Invoke();

        if (connected == true)
        {
            StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x7F, 0xD9, 0x8F));
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x9A, 0xE6, 0xA8));
            StatusText.Text = _l10n.Get("ExtGuide.StatusConnected");
            return;
        }

        StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x7D, 0x87, 0x9A));
        StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0xA9, 0xB4, 0xC4));
        StatusText.Text = connected is null
            ? _l10n.Get("ExtGuide.StatusUnknown")
            : _l10n.Get("ExtGuide.StatusNotConnected");
    }

    private void OnLanguageChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplyText));
            return;
        }

        ApplyText();
    }

    private void OnDontAskAgainChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressDismissHandler)
        {
            return;
        }

        _persistDismissed?.Invoke(DontAskAgain);
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (TrySetClipboard(ExtensionDirectory))
        {
            ShowPathStatus(_l10n.Get("ExtGuide.PathCopied"));
        }
    }

    private void OnCopyChromeClick(object sender, RoutedEventArgs e)
    {
        if (TrySetClipboard(ChromeExtensionsUri))
        {
            ShowPathStatus(_l10n.Format("ExtGuide.UriCopied", ChromeExtensionsUri));
        }
    }

    private void OnCopyEdgeClick(object sender, RoutedEventArgs e)
    {
        if (TrySetClipboard(EdgeExtensionsUri))
        {
            ShowPathStatus(_l10n.Format("ExtGuide.UriCopied", EdgeExtensionsUri));
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var opened = TryOpenDirectory(ExtensionDirectory, _l10n, out var detail);
        if (!opened)
        {
            ShowPathStatus(_l10n.Get("ExtGuide.OpenFolderFailed"));
            DiagnosticLog.Write("ext-guide", "open folder failed: " + detail);
            return;
        }

        ShowPathStatus(_l10n.Get("ExtGuide.FolderOpened"));
    }

    /// <summary>把路径状态提示写进窗口。文案已在调用方本地化。</summary>
    private void ShowPathStatus(string text)
    {
        PathStatusText.Text = text;
    }

    /// <summary>
    /// 复制到剪贴板。剪贴板被其他进程占用时会抛异常，
    /// 这里重试两次后放弃——绝不把异常抛给用户。
    /// </summary>
    internal static bool TrySetClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.ExternalException)
            {
                // 剪贴板被占用：短暂让出后再试。
                Thread.Sleep(40);
            }
        }

        return false;
    }

    /// <summary>
    /// 用资源管理器打开扩展目录。目录不存在时先创建，
    /// 避免用户在"扩展还没部署"的极端情况下点按钮毫无反应。
    /// </summary>
    internal static bool TryOpenDirectory(
        string directory,
        LocalizationService? localization,
        out string detail)
    {
        detail = string.Empty;
        try
        {
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directory}\"",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }
}
