using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using AgentCue.App.ViewModels;
using AgentCue.Collectors.Notifications;
using AgentCue.Core.Services;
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
    private readonly Action? _showOnboarding;
    private readonly Action? _openFeedback;
    private readonly Action? _openExtensionGuide;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly ToolStripMenuItem _trialItem;
    private readonly ToolStripMenuItem[] _languageItems;
    private readonly Icon _icon;
    private readonly Dispatcher _dispatcher;
    private bool _startupGuidancePending;
    private bool _disposed;
    private TrialStatus _trialStatus = TrialStatus.Active;
    private int _trialDays = 30;
    private string _updateVersion = string.Empty;
    private string _changelogZh = string.Empty;
    private string _changelogEn = string.Empty;
    private string? _downloadUrl;

    public TrayIconService(
        IslandViewModel viewModel,
        MainWindow window,
        Action exit,
        SelfNotificationSuppressor? selfNotifications = null,
        EnvironmentSelfCheckService? environmentCheck = null,
        LocalizationService? localization = null,
        Dispatcher? dispatcher = null,
        Action? showOnboarding = null,
        Action? openFeedback = null,
        Action? openExtensionGuide = null)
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
        _showOnboarding = showOnboarding;
        _openFeedback = openFeedback;
        _openExtensionGuide = openExtensionGuide;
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
        _updateItem = new ToolStripMenuItem { Tag = MenuKeys.Update, Visible = false };
        _updateItem.Click += (_, _) => OpenAvailableUpdate();
        _trialItem = new ToolStripMenuItem { Tag = MenuKeys.Trial, Enabled = false };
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
            Text = _l10n.Get("Tray.Tooltip"),
            Visible = true,
            ContextMenuStrip = _menu
        };
        // 必须在 _notifyIcon 创建之后调用：ApplyLanguageToMenu 会写 _notifyIcon.Text。
        // 构造时同步一次，否则首次右键前所有菜单项文本都是空字符串。
        ApplyLanguageToMenu();
        // 菜单是懒绘制的，每次弹出前重建一遍，杜绝任何"切了语言但菜单没更新"的情况。
        _menu.Opening += OnMenuOpening;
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
        menu.Items.Add(_updateItem);
        menu.Items.Add(_trialItem);
        menu.Items.Add(CreateMenuItem(MenuKeys.ToggleIsland, (_, _) =>
        {
            if (IsTrialExpired())
            {
                return;
            }

            _window.ToggleIslandVisibility();
        }));
        menu.Items.Add(CreateMenuItem(MenuKeys.ResetIslandPosition, (_, _) => _window.ResetIslandPosition()));
        menu.Items.Add(CreateMenuItem(MenuKeys.EnvironmentCheck, (_, _) => OpenSetupGuide()));
        menu.Items.Add(CreateMenuItem(MenuKeys.BrowserExtensionGuide, (_, _) => _openExtensionGuide?.Invoke()));
        menu.Items.Add(CreateMenuItem(MenuKeys.QuickStart, (_, _) =>
        {
            if (IsTrialExpired())
            {
                return;
            }

            _showOnboarding?.Invoke();
        }));
        menu.Items.Add(CreateMenuItem(MenuKeys.ClearAll, (_, _) => Run(_viewModel.ClearAllAsync)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(CreateMenuItem(MenuKeys.SendTest, (_, _) => Run(SendTestNotificationAsync)));
        menu.Items.Add(CreateMenuItem(MenuKeys.OpenConfig, (_, _) => OpenConfigDirectory()));
        menu.Items.Add(CreateMenuItem(MenuKeys.OpenDiagnostics, (_, _) => OpenDiagnosticsLog()));
        menu.Items.Add(CreateMenuItem(MenuKeys.Feedback, (_, _) => _openFeedback?.Invoke()));
        menu.Items.Add(new ToolStripSeparator());

        var languageMenu = new ToolStripMenuItem(_l10n.Get("Tray.Language")) { Tag = MenuKeys.Language };
        foreach (var item in _languageItems)
        {
            languageMenu.DropDownItems.Add(item);
        }

        menu.Items.Add(languageMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(CreateMenuItem(MenuKeys.Exit, (_, _) => _exit()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem
        {
            Tag = MenuKeys.Copyright,
            Enabled = false
        });
        return menu;
    }

    /// <summary>创建带语义 Tag 的菜单项；文本在 <see cref="ApplyLanguageToMenu"/> 里按当前语言填充。</summary>
    private static ToolStripMenuItem CreateMenuItem(string key, EventHandler onClick)
    {
        var item = new ToolStripMenuItem { Tag = key };
        item.Click += onClick;
        return item;
    }

    /// <summary>菜单弹出前刷新一次，保证文案与当前语言、自启状态始终一致。</summary>
    private void OnMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        ApplyLanguageToMenu();
    }

    /// <summary>
    /// 重建全部菜单文案与勾选状态。
    /// 直接按控件树遍历定位，比按下标映射更不容易在增删菜单项时错位。
    /// </summary>
    private void ApplyLanguageToMenu()
    {
        if (_disposed)
        {
            return;
        }

        // 防御：构造函数里 _notifyIcon 与 _menu 的创建顺序曾导致空引用。
        // 这里显式判空，让"时序调整"退化为"本次不更新"而不是启动即崩。
        if (_menu is null)
        {
            return;
        }

        // NotifyIcon 在构造尾部才赋值；它未就绪时只更新菜单文本即可。
        if (_notifyIcon is not null)
        {
            _notifyIcon.Text = _l10n.Get("Tray.Tooltip");
        }

        _autoStartItem.Text = _l10n.Get("Tray.AutoStart");
        _autoStartItem.Checked = _autoStart.IsEnabled();

        foreach (ToolStripItem item in _menu.Items)
        {
            if (item is not ToolStripMenuItem menuItem || menuItem.IsMdiWindowListEntry)
            {
                continue;
            }

            // 语言父菜单：自身文本单独本地化，其子项由下面统一处理。
            if (string.Equals(menuItem.Tag as string, MenuKeys.Language, StringComparison.Ordinal))
            {
                menuItem.Text = _l10n.Get("Tray.Language");
                continue;
            }

            menuItem.Text = MenuLabelFor(menuItem);
            if (string.Equals(menuItem.Tag as string, MenuKeys.ToggleIsland, StringComparison.Ordinal)
                || string.Equals(menuItem.Tag as string, MenuKeys.QuickStart, StringComparison.Ordinal))
            {
                menuItem.Enabled = !IsTrialExpired();
            }
        }

        foreach (var item in _languageItems)
        {
            var language = item.Tag as string ?? LocalizationService.Auto;
            item.Text = LanguageLabel(language);
            item.Checked = string.Equals(_l10n.ConfiguredLanguage, language, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 按菜单项已有的语义映射到本地化键。
    /// 通过 Tag 记录语义，避免用文本内容反查（文本会随语言变化）。
    /// </summary>
    private string MenuLabelFor(ToolStripMenuItem item)
    {
        var key = item.Tag as string;
        var label = key switch
        {
            MenuKeys.ToggleIsland => _l10n.Get("Tray.ToggleIsland"),
            MenuKeys.ResetIslandPosition => _l10n.Get("Tray.ResetIslandPosition"),
            MenuKeys.EnvironmentCheck => _l10n.Get("Tray.EnvironmentCheck"),
            MenuKeys.BrowserExtensionGuide => _l10n.Get("Tray.BrowserExtensionGuide"),
            MenuKeys.QuickStart => _l10n.Get("Tray.QuickStart"),
            MenuKeys.ClearAll => _l10n.Get("Tray.ClearAll"),
            MenuKeys.SendTest => _l10n.Get("Tray.SendTest"),
            MenuKeys.OpenConfig => _l10n.Get("Tray.OpenConfig"),
            MenuKeys.OpenDiagnostics => _l10n.Get("Tray.OpenDiagnostics"),
            MenuKeys.Feedback => _l10n.Get("Tray.Feedback"),
            MenuKeys.Exit => _l10n.Get("Tray.Exit"),
            MenuKeys.Copyright => _l10n.Get("Tray.Copyright"),
            MenuKeys.Update => _l10n.Format("Tray.UpdateAvailable", string.IsNullOrWhiteSpace(_updateVersion) ? "…" : _updateVersion),
            MenuKeys.Trial => _trialStatus == TrialStatus.Expired
                ? _l10n.Get("Tray.TrialExpired")
                : _l10n.Format("Tray.TrialActive", _trialDays),
            _ => null
        };

        return label ?? item.Text ?? string.Empty;
    }

    private static class MenuKeys
    {
        public const string ToggleIsland = "menu.toggle-island";
        public const string ResetIslandPosition = "menu.reset-island-position";
        public const string EnvironmentCheck = "menu.environment-check";
        public const string BrowserExtensionGuide = "menu.browser-extension-guide";
        public const string QuickStart = "menu.quick-start";
        public const string ClearAll = "menu.clear-all";
        public const string SendTest = "menu.send-test";
        public const string OpenConfig = "menu.open-config";
        public const string OpenDiagnostics = "menu.open-diagnostics";
        public const string Language = "menu.language";
        public const string Exit = "menu.exit";
        public const string Feedback = "menu.feedback";
        public const string Update = "menu.update";
        public const string Trial = "menu.trial";
        public const string Copyright = "menu.copyright";
    }

    private bool IsTrialExpired()
    {
        return _trialStatus == TrialStatus.Expired;
    }

    /// <summary>托盘只读试用状态。到期时文案切换为“试用已到期”，并禁用灵动岛与新手引导入口。</summary>
    public void SetTrialStatus(TrialStatus status, int daysRemaining)
    {
        _trialStatus = status;
        _trialDays = Math.Max(0, daysRemaining);
        if (_dispatcher.CheckAccess())
        {
            ApplyLanguageToMenu();
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(ApplyLanguageToMenu));
        }
    }

    /// <summary>在菜单顶部显示新版本入口。点击后由 <see cref="OpenAvailableUpdate"/> 展示日志并打开下载地址。</summary>
    public void ShowUpdateAvailable(string version, string? changelogZh, string? changelogEn, string? downloadUrl)
    {
        _updateVersion = version ?? string.Empty;
        _changelogZh = changelogZh ?? string.Empty;
        _changelogEn = changelogEn ?? string.Empty;
        _downloadUrl = downloadUrl;
        _updateItem.Visible = !string.IsNullOrWhiteSpace(_updateVersion);
        if (_dispatcher.CheckAccess())
        {
            ApplyLanguageToMenu();
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(ApplyLanguageToMenu));
        }
    }

    /// <summary>即将到期的每日一次温和提示。</summary>
    public void ShowTrialExpiringBalloon(int daysRemaining)
    {
        if (_disposed)
        {
            return;
        }

        ShowSelfBalloon(
            _l10n.Get("Balloon.AgentCue"),
            _l10n.Format("Balloon.TrialExpiring", Math.Max(0, daysRemaining)),
            ToolTipIcon.Info);
    }

    private void OpenAvailableUpdate()
    {
        var changelog = _l10n.IsChinese ? _changelogZh : _changelogEn;
        if (string.IsNullOrWhiteSpace(changelog))
        {
            changelog = _l10n.IsChinese ? _changelogEn : _changelogZh;
        }

        if (!string.IsNullOrWhiteSpace(changelog))
        {
            System.Windows.MessageBox.Show(
                changelog,
                _l10n.Format("Tray.UpdateAvailable", _updateVersion),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }

        if (string.IsNullOrWhiteSpace(_downloadUrl))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_downloadUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    /// <summary>
    /// 语言项的显示名。三项各显示单一语言的自称（简体中文 / English），
    /// 不使用 "中文 / English" 这类混排格式。
    /// </summary>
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
