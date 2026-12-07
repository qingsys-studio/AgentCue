using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using AgentCue.App.ViewModels;
using AgentCue.Collectors.Notifications;
using AgentCue.Core.Storage;

namespace AgentCue.App.Services;

internal sealed class TrayIconService : IDisposable
{
    private readonly IslandViewModel _viewModel;
    private readonly MainWindow _window;
    private readonly Action _exit;
    private readonly AutoStartService _autoStart;
    private readonly SelfNotificationSuppressor _selfNotifications;
    private readonly EnvironmentSelfCheckService? _environmentCheck;
    private readonly LocalizationService _l10n;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem[] _languageItems;
    private readonly Icon _icon;
    private readonly Dispatcher _dispatcher;
    private bool _startupGuidancePending;
    private bool _disposed;

    public TrayIconService(
        IslandViewModel viewModel,
        MainWindow window,
        Action exit,
        SelfNotificationSuppressor? selfNotifications = null,
        EnvironmentSelfCheckService? environmentCheck = null,
        LocalizationService? localization = null,
        Dispatcher? dispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(exit);
        _viewModel = viewModel;
        _window = window;
        _exit = exit;
        _selfNotifications = selfNotifications ?? new SelfNotificationSuppressor();
        _environmentCheck = environmentCheck;
        _l10n = localization ?? LocalizationService.Current;
        // UI 线程调度器：菜单文本更新必须回到它上面执行（WinForms 控件非线程安全）。
        _dispatcher = dispatcher ?? window.Dispatcher;
        _autoStart = new AutoStartService();
        _icon = CreateIcon();
        _autoStartItem = new ToolStripMenuItem
        {
            CheckOnClick = false,
            Checked = _autoStart.IsEnabled()
        };
        _autoStartItem.Click += (_, _) => ToggleAutoStart();
        _languageItems =
        [
            CreateLanguageItem(LocalizationService.Auto),
            CreateLanguageItem(LocalizationService.ChineseSimplified),
            CreateLanguageItem(LocalizationService.English)
        ];
        _menu = BuildMenu();
        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "AgentCue",
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.BalloonTipClicked += OnBalloonTipClicked;
        _notifyIcon.DoubleClick += OnTrayDoubleClick;
        _viewModel.NotificationRaised += OnNotificationRaised;
        _l10n.LanguageChanged += OnLanguageChanged;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _l10n.LanguageChanged -= OnLanguageChanged;
        _viewModel.NotificationRaised -= OnNotificationRaised;
        _notifyIcon.BalloonTipClicked -= OnBalloonTipClicked;
        _notifyIcon.DoubleClick -= OnTrayDoubleClick;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip = null;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }

    private ToolStripMenuItem CreateLanguageItem(string language)
    {
        var item = new ToolStripMenuItem { CheckOnClick = false, Tag = language };
        item.Click += (_, _) => SwitchLanguage(language);
        return item;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.ToggleIsland"), null, (_, _) => _window.ToggleIslandVisibility()));
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.EnvironmentCheck"), null, (_, _) => OpenSetupGuide()));
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.ClearAll"), null, (_, _) => Run(_viewModel.ClearAllAsync)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.SendTest"), null, (_, _) => Run(SendTestNotificationAsync)));
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.OpenConfig"), null, (_, _) => OpenConfigDirectory()));
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.OpenDiagnostics"), null, (_, _) => OpenDiagnosticsLog()));
        menu.Items.Add(new ToolStripSeparator());

        var languageMenu = new ToolStripMenuItem(_l10n.Get("Tray.Language"));
        foreach (var item in _languageItems)
        {
            languageMenu.DropDownItems.Add(item);
        }

        menu.Items.Add(languageMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem(_l10n.Get("Tray.Exit"), null, (_, _) => _exit()));
        return menu;
    }

    /// <summary>
    /// 语言切换后重建全部菜单文案与勾选状态，并刷新悬停提示。
    /// 菜单是每次右键弹出时才绘制的，因此这里只需要把文本改掉。
    /// </summary>
    private void ApplyLanguageToMenu()
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Text = _l10n.Get("Tray.Tooltip");
        _autoStartItem.Text = _l10n.Get("Tray.AutoStart");

        var labels = new[]
        {
            _l10n.Get("Tray.ToggleIsland"),
            _l10n.Get("Tray.EnvironmentCheck"),
            _l10n.Get("Tray.ClearAll"),
            null,
            _l10n.Get("Tray.AutoStart"),
            _l10n.Get("Tray.SendTest"),
            _l10n.Get("Tray.OpenConfig"),
            _l10n.Get("Tray.OpenDiagnostics"),
            null,
            _l10n.Get("Tray.Language"),
            null,
            _l10n.Get("Tray.Exit")
        };

        for (var i = 0; i < _menu.Items.Count && i < labels.Length; i++)
        {
            if (labels[i] is null)
            {
                continue;
            }

            _menu.Items[i].Text = labels[i];
        }

        foreach (var item in _languageItems)
        {
            var language = item.Tag as string ?? LocalizationService.Auto;
            item.Text = LanguageLabel(language);
            item.Checked = string.Equals(_l10n.ConfiguredLanguage, language, StringComparison.Ordinal);
        }
    }

    private string LanguageLabel(string language)
    {
        return language switch
        {
            LocalizationService.ChineseSimplified => _l10n.Get("Tray.LanguageChinese"),
            LocalizationService.English => _l10n.Get("Tray.LanguageEnglish"),
            _ => _l10n.Get("Tray.LanguageAuto")
        };
    }

    private void SwitchLanguage(string language)
    {
        if (string.Equals(_l10n.ConfiguredLanguage, language, StringComparison.Ordinal))
        {
            return;
        }

        // SetLanguage 会落盘并触发 LanguageChanged，菜单/灵动岛/引导窗都在该事件里刷新。
        _l10n.SetLanguage(language);
        ShowSelfBalloon(
            _l10n.Get("Balloon.AgentCue"),
            _l10n.Format("Balloon.LanguageSwitched", _l10n.DisplayName(language)),
            ToolTipIcon.Info);
    }

    private void OnLanguageChanged()
    {
        if (_disposed)
        {
            return;
        }

        // 语言切换可能来自非 UI 线程（例如钩子刷新后的回调）。
        // WinForms 菜单不是线程安全的，必须无条件经 WPF Dispatcher 调度；
        // 旧写法 `_menu.IsHandleCreated && _menu.InvokeRequired` 在菜单从未弹出过时
        // IsHandleCreated 为 false，会直接短路到跨线程更新。
        if (_dispatcher.CheckAccess())
        {
            ApplyLanguageToMenu();
            return;
        }

        _ = _dispatcher.BeginInvoke(new Action(ApplyLanguageToMenu));
    }

    /// <summary>打开环境与权限自检窗；已有实例时仅前置激活，不重复创建。</summary>
    public void OpenSetupGuide()
    {
        if (_disposed)
        {
            return;
        }

        _environmentCheck?.ShowGuide();
    }

    private void ToggleAutoStart()
    {
        var target = !_autoStartItem.Checked;
        if (_autoStart.SetEnabled(target))
        {
            _autoStartItem.Checked = target;
            ShowSelfBalloon(
                _l10n.Get("Balloon.AgentCue"),
                _l10n.Get(target ? "Balloon.AutoStartOn" : "Balloon.AutoStartOff"),
                ToolTipIcon.Info);
            return;
        }

        ShowSelfBalloon(_l10n.Get("Balloon.AgentCue"), _l10n.Get("Balloon.AutoStartFailed"), ToolTipIcon.Warning);
    }

    private async Task SendTestNotificationAsync()
    {
        await _viewModel.EnqueueMockTaskAsync("test").ConfigureAwait(true);
        ShowSelfBalloon(_l10n.Get("Balloon.AgentCue"), _l10n.Get("Balloon.TestSent"), ToolTipIcon.Info);
    }

    /// <summary>
    /// 统一出口：先登记自发气泡文本，再真正弹出。采集端据此识别并抑制自身的通知。
    /// </summary>
    private void ShowSelfBalloon(string title, string text, ToolTipIcon icon)
    {
        _selfNotifications.Register(title, text);
        _notifyIcon.ShowBalloonTip(1800, title, text, icon);
    }

    private static void Run(Func<Task> action)
    {
        _ = RunAsync(action);
    }

    private static async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] tray action failed: {ex}");
        }
    }

    private void OpenConfigDirectory()
    {
        try
        {
            var directory = AppPaths.Current.ConfigDirectory;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] open config failed: {ex}");
        }
    }

    private void OpenDiagnosticsLog()
    {
        try
        {
            var directory = AppPaths.Current.DataDirectory;
            Directory.CreateDirectory(directory);
            var path = AppPaths.Current.DiagnosticsLogPath;
            if (!File.Exists(path))
            {
                File.WriteAllText(path, string.Empty);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] open diagnostics failed: {ex}");
            ShowSelfBalloon(_l10n.Get("Balloon.AgentCue"), _l10n.Get("Balloon.OpenLogFailed"), ToolTipIcon.Warning);
        }
    }

    private void OnNotificationRaised(object? sender, IslandNotificationEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        ShowSelfBalloon(e.Title, e.Message, ToolTipIcon.Info);
    }

    /// <summary>
    /// 启动期一次性引导气泡：点击后打开自检窗。
    /// 与普通通知气泡区分开，避免通知气泡被误判为引导入口。
    /// </summary>
    public void ShowStartupGuidanceBalloon()
    {
        if (_disposed)
        {
            return;
        }

        _startupGuidancePending = true;
        ShowSelfBalloon(
            _l10n.Get("Balloon.AgentCue"),
            _l10n.Get("Balloon.StartupGuidance"),
            ToolTipIcon.Info);
    }

    private void OnBalloonTipClicked(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_startupGuidancePending)
        {
            return;
        }

        _startupGuidancePending = false;
        OpenSetupGuide();
    }

    private void OnTrayDoubleClick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        OpenSetupGuide();
    }

    /// <summary>
    /// 托盘图标：直接取 csproj 里嵌入的 <c>Assets\AgentCue.ico</c>，
    /// 与 exe 文件图标、安装包图标共用同一份设计稿。
    /// 多尺寸 ico 由 <c>LoadIcon(size)</c> 让系统按 DPI 自动挑选最合适的一档。
    /// </summary>
    private static Icon CreateIcon()
    {
        var loaded = TryLoadEmbeddedIcon(32) ?? TryLoadExecutableIcon();
        if (loaded is not null)
        {
            return loaded;
        }

        // 极端兜底：嵌入资源与 exe 图标都取不到时，画一个纯色圆点，
        // 保证托盘区始终有可见图标而不是空白。
        return CreateFallbackIcon();
    }

    private static Icon? TryLoadEmbeddedIcon(int size)
    {
        try
        {
            using var stream = typeof(TrayIconService).Assembly
                .GetManifestResourceStream("AgentCue.App.Assets.AgentCue.ico");
            if (stream is null)
            {
                return null;
            }

            // 用 size 让 GDI 从多尺寸 ico 里挑选最接近的一帧，
            // 直接 new Icon(stream) 会固定成 32px 再被缩放，边缘发虚。
            return new Icon(stream, size, size);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] load embedded icon failed: {ex}");
            return null;
        }
    }

    private static Icon? TryLoadExecutableIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
            {
                return null;
            }

            return Icon.ExtractAssociatedIcon(exe);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AgentCue] extract exe icon failed: {ex}");
            return null;
        }
    }

    private static Icon CreateFallbackIcon()
    {
        using var bitmap = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var background = new SolidBrush(Color.FromArgb(235, 14, 18, 26));
            graphics.FillEllipse(background, 1, 1, 30, 30);
            using var core = new SolidBrush(Color.FromArgb(255, 125, 236, 255));
            graphics.FillEllipse(core, 9, 13, 14, 6);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
