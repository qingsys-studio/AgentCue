using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Engine;
using AgentCue.Core.Services;
using AgentCue.Core.Storage;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Collectors.Diagnostics;
using AgentCue.Routers;

namespace AgentCue.App;

public partial class App : Application
{
    private IslandViewModel? _viewModel;
    private MainWindow? _window;
    private TrayIconService? _tray;
    private EnvironmentSelfCheckService? _environmentCheck;
    private CollectorHostService? _host;
    private RulesConfig? _rules;
    private AppPaths? _paths;
    private TrialService? _trial;
    private TrialExpiredWindow? _expiredWindow;
    private FeedbackClient? _feedback;
    private ForegroundWindowMonitor? _foreground;
    private BrowserExtensionService? _browserExtension;
    private CancellationTokenSource? _lifetime;
    private int _crashPromptOpen;
    private bool _exitRequested;
    private bool _trialExpired;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 必须先于单实例锁与主窗口：这些是无窗体短命子命令，不参与互斥、不建窗口。
        if (UninstallHooksCommand.IsInvocation(e.Args))
        {
            // 卸载期清理外部工具钩子；异常全捕获，永远以 0 退出，不阻塞卸载流程。
            var exitCode = UninstallHooksCommand.Run();
            Shutdown(exitCode);
            return;
        }

        if (EmitCommandHandler.IsEmitInvocation(e.Args))
        {
            var input = Console.IsInputRedirected ? SafeReadStdin() : null;
            var exitCode = EmitCommandHandler.RunAsync(e.Args, input).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }

        // 混淆后的无窗体门禁：不建窗口、不写用户目录，也不受试用到期影响。
        if (SmokeCheckCommand.IsInvocation(e.Args))
        {
            var exitCode = SmokeCheckCommand.Run();
            Shutdown(exitCode);
            return;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandled;
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
        if (!SingleInstanceManager.TryAcquire())
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _ = StartAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            var stop = _host?.StopAsync(CancellationToken.None);
            if (stop is not null && !stop.Wait(TimeSpan.FromSeconds(3)))
            {
                Debug.WriteLine("[AgentCue] collector stop timed out");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }

        try
        {
            _lifetime?.Cancel();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }

        _feedback?.Dispose();
        _feedback = null;
        if (_foreground is not null)
        {
            _foreground.ForegroundDwelled -= OnForegroundDwelled;
            _foreground.Dispose();
            _foreground = null;
        }

        _viewModel?.Dispose();
        _viewModel = null;
        _tray?.Dispose();
        _tray = null;
        try
        {
            LocalizationService.Current.LanguageChanged -= OnLanguageChangedForHooks;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }

        SingleInstanceManager.Release();
        base.OnExit(e);
    }

    private void OnForegroundDwelled(object? sender, ForegroundDwellEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _ = _viewModel.OnForegroundDwelledAsync(e.Hwnd);
    }

    private static string? SafeReadStdin()
    {
        try
        {
            return EmitCommandHandler.ReadUtf8(Console.OpenStandardInput());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task StartAsync()
    {
        try
        {
            // 路径解析统一走 AppPaths：安装版落在 %LOCALAPPDATA%\AgentCue，
            // 同级存在 portable.flag 时回退到 exe 同级目录。
            var paths = AppPaths.Current;
            paths.TryMigrateLegacyRules();
            var rules = new ConfigLoader().LoadOrCreate(paths.RulesFilePath);
            _paths = paths;
            _rules = rules;

            // 语言必须在任何界面构造之前就位，否则首帧会闪一下默认语言。
            // SetLanguage 内部会归一化（"klingon" → "auto"）并写回配置，
            // 因此手工改坏的 rules.json 会在下次启动时自愈。
            var localization = LocalizationService.Current;
            localization.SetLanguage(rules.Language);

            _lifetime = new CancellationTokenSource();
            _feedback = new FeedbackClient(rules.FeedbackEndpoint);
            _trial = new TrialService(
                paths.DataDirectory,
                diagnostic: message => DiagnosticLog.Write("trial", message, rules.EnableDiagnosticsLog));
            var trialState = _trial.Evaluate();

            // 浏览器扩展静默部署：必须在采集器与托盘就绪前完成，
            // 这样托盘菜单一点就能拿到真实路径。失败只记日志，绝不阻断启动。
            _browserExtension = new BrowserExtensionService(
                paths,
                rules.EnableDiagnosticsLog,
                probeConnected: () => _host?.IsBrowserExtensionActive());
            var extensionDeploy = _browserExtension.SyncOnStartup();
            if (!extensionDeploy.Succeeded)
            {
                Debug.WriteLine("[AgentCue] browser extension deploy failed: " + extensionDeploy.Detail);
            }

            var engine = new TaskQueueEngine(new JsonFileQueueStore(paths.QueueSnapshotPath), rules);
            Action<string>? routerLog = rules.EnableDiagnosticsLog
                ? message => DiagnosticLog.Write("router", message)
                : null;
            var tabSwitcher = new BrowserTabUiaSwitcher(diagnosticsEnabled: rules.EnableDiagnosticsLog);
            var router = new TaskRouter(
            [
                new HwndWindowActivator(log: routerLog),
                new WorkspaceWindowActivator(
                    log: routerLog,
                    tabSwitcher: tabSwitcher,
                    dispatchBrowserFocus: (clientId, tabId, windowId) =>
                        _host?.TryDispatchBrowserFocus(clientId, tabId, windowId) ?? false),
                new AppWindowActivator(
                    tabSwitcher: tabSwitcher,
                    log: routerLog ?? (_ => { })),
                new TerminalWindowActivator(log: routerLog)
            ]);
            var viewModel = new IslandViewModel(
                engine,
                Dispatcher,
                router,
                localization: localization);
            _foreground = new ForegroundWindowMonitor();
            _foreground.ForegroundDwelled += OnForegroundDwelled;
            _foreground.Start();
            await engine.InitializeAsync().ConfigureAwait(true);
            viewModel.Sync(engine.GetSnapshot());

            _viewModel = viewModel;
            var trialExpired = trialState.Status == TrialStatus.Expired;
            _trialExpired = trialExpired;
            if (!trialExpired)
            {
                var host = new CollectorHostService(
                    engine,
                    rules,
                    openCodePermissionTitle: localization.Get("Hook.PermissionTitle"),
                    confirmedResumeSubtitle: () => localization.Get("Emit.ConfirmedResume"),
                    hostLocator: DesktopHostLookup.Locate,
                    browserPairingPrompt: new BrowserPairingPrompt());
                _host = host;
                await host.StartAsync(CancellationToken.None).ConfigureAwait(true);
                _environmentCheck = new EnvironmentSelfCheckService(
                    new NotificationEnvironmentAdvisor(),
                    () => host.HookResults,
                    rules.EnableDiagnosticsLog,
                    localization);
            }

            _window = new MainWindow(viewModel, PersistIslandPosition);
            _window.RestorePlacement(rules.WindowLeft, rules.WindowTop);
            MainWindow = _window;
            _tray = new TrayIconService(
                viewModel,
                _window,
                RequestExit,
                _host?.SelfSuppressor,
                _environmentCheck,
                localization,
                showOnboarding: ShowOnboarding,
                openFeedback: OpenUnifiedFeedback,
                openExtensionGuide: ShowBrowserExtensionGuide);
            _tray.SetTrialStatus(trialState.Status, trialState.DaysRemaining);
            if (trialExpired)
            {
                ShowTrialExpiredWindow();
            }
            else
            {
                _window.Show();
                if (!rules.OnboardingCompleted)
                {
                    ShowOnboarding();
                }

                RunStartupEnvironmentCheck();
                ScheduleBrowserExtensionPrompt();
                if (trialState.Status == TrialStatus.ExpiringSoon && _trial.TryConsumeDailyNotice(trialState))
                {
                    _tray.ShowTrialExpiringBalloon(trialState.DaysRemaining);
                }
            }

            ScheduleSilentUpdateCheck();

            // 语言切换后 OpenCode 插件的确认提示标题也要跟着变，
            // 因此每次切换都重新跑一次幂等钩子集成。
            localization.LanguageChanged += OnLanguageChangedForHooks;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (_host is not null)
            {
                try
                {
                    await _host.StopAsync(CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception stopEx)
                {
                    Debug.WriteLine(stopEx);
                }
            }

            MessageBox.Show(ex.Message, "AgentCue", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    /// <summary>
    /// 打开 3 步引导。采集服务已经在此之前启动，窗口本身非模态。
    /// 环境摘要在后台读取，避免卡住首帧。
    /// </summary>
    private void ShowOnboarding()
    {
        if (_trialExpired)
        {
            return;
        }

        var existing = Windows.OfType<OnboardingWindow>().FirstOrDefault(window => window.IsLoaded);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var check = _environmentCheck;
        var localization = LocalizationService.Current;
        var viewModel = _viewModel;
        _ = Task.Run(() =>
        {
            EnvironmentCheckReport? report = null;
            try
            {
                report = check?.Check();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AgentCue] onboarding environment check failed: " + ex);
            }

            Dispatcher.BeginInvoke(new Action(() => OpenOnboardingWindow(report, localization, viewModel)));
        });
    }

    private void OpenOnboardingWindow(
        EnvironmentCheckReport? report,
        LocalizationService localization,
        IslandViewModel? viewModel)
    {
        var existing = Windows.OfType<OnboardingWindow>().FirstOrDefault(window => window.IsLoaded);
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        if (viewModel is null)
        {
            return;
        }

        var window = new OnboardingWindow(
            localization,
            () => DescribeEnvironment(report, localization),
            () => viewModel.EnqueueDemoCardAsync(),
            MarkOnboardingCompleted);
        window.Show();
    }

    private static string DescribeEnvironment(EnvironmentCheckReport? report, LocalizationService localization)
    {
        if (report is null)
        {
            return localization.Get("Onboarding.EnvironmentUnavailable");
        }

        var ready = localization.Get("Setup.StatusReady");
        var pending = localization.Get("Setup.StatusPending");
        return localization.Format(
            "Onboarding.EnvironmentSummary",
            report.SystemToastDisabled ? pending : ready,
            report.AnyHookEnabled ? ready : pending,
            report.AnyBrowserAuthorizedAiSite ? ready : pending);
    }

    private void PersistIslandPosition(double? left, double? top)
    {
        var rules = _rules;
        var paths = _paths;
        if (rules is null || paths is null)
        {
            return;
        }

        if (Nullable.Equals(rules.WindowLeft, left) && Nullable.Equals(rules.WindowTop, top))
        {
            return;
        }

        rules.WindowLeft = left;
        rules.WindowTop = top;
        try
        {
            new ConfigLoader().Save(paths.RulesFilePath, rules);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] persist island position failed: " + ex);
        }
    }

    private void MarkOnboardingCompleted()
    {
        var rules = _rules;
        var paths = _paths;
        if (rules is null || paths is null)
        {
            return;
        }

        rules.OnboardingCompleted = true;
        try
        {
            new ConfigLoader().Save(paths.RulesFilePath, rules);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] persist onboarding flag failed: " + ex);
        }
    }

    /// <summary>
    /// 启动期智能静默检测：后台执行一次只读自检并写摘要日志；
    /// 仅在确实需要引导时弹一次气泡，正常用户零打扰。
    /// </summary>
    private void RunStartupEnvironmentCheck()
    {
        var check = _environmentCheck;
        var tray = _tray;
        if (check is null || tray is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var report = check.CheckForStartupGuidance();
                if (report is null)
                {
                    return;
                }

                Dispatcher.BeginInvoke(new Action(tray.ShowStartupGuidanceBalloon));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AgentCue] startup environment check failed: " + ex);
            }
        });
    }

    /// <summary>
    /// 语言切换后重新执行一次幂等钩子集成：
    /// OpenCode 插件里的"等待确认"标题需要跟着新语言重写。
    /// 集成在后台线程执行，避免托盘菜单点击时卡住 UI。
    /// </summary>
    private void OnLanguageChangedForHooks()
    {
        var host = _host;
        var localization = LocalizationService.Current;
        if (host is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                host.RefreshHooks(localization.Get("Hook.PermissionTitle"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AgentCue] hook refresh after language change failed: " + ex);
            }
        });
    }

    private void RequestExit()
    {
        if (_exitRequested)
        {
            return;
        }

        _exitRequested = true;
        Dispatcher.BeginInvoke(ExitCore, DispatcherPriority.Normal);
    }

    private void ExitCore()
    {
        _window?.PrepareForExit();
        _tray?.Dispose();
        _tray = null;
        _window?.Close();
        Shutdown();
    }

    private void OpenUnifiedFeedback()
    {
        UnifiedFeedbackPortal.TryOpen(LocalizationService.Current);
    }

    /// <summary>
    /// 打开浏览器扩展安装引导窗。托盘菜单随时可点。
    /// 勾选"下次不再自动弹出"会立即落盘，关窗不再重复提示。
    /// </summary>
    private void ShowBrowserExtensionGuide()
    {
        var service = _browserExtension;
        if (service is null)
        {
            return;
        }

        service.ShowGuide(_rules, PersistBrowserExtensionGuideDismissed);
    }

    /// <summary>
    /// 首次启动的克制提示：用户没关过，且没检测到扩展连接时才弹一次。
    /// 延迟 2.5 秒，让灵动岛与新手指引先落定，避免两个窗口同时抢焦点。
    /// </summary>
    private void ScheduleBrowserExtensionPrompt()
    {
        var service = _browserExtension;
        var rules = _rules;
        var lifetime = _lifetime;
        if (service is null || rules is null || lifetime is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // 判定放到延迟之后：给扩展一个连上来的机会，避免装好了还被提示。
            if (!service.ShouldPromptOnStartup(rules))
            {
                return;
            }

            try
            {
                await Dispatcher.InvokeAsync(ShowBrowserExtensionGuide);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AgentCue] extension prompt failed: " + ex);
            }
        });
    }

    /// <summary>持久化"下次不再自动弹出"。</summary>
    private void PersistBrowserExtensionGuideDismissed(bool dismissed)
    {
        var rules = _rules;
        var paths = _paths;
        if (rules is null || paths is null || rules.BrowserExtensionGuideDismissed == dismissed)
        {
            return;
        }

        rules.BrowserExtensionGuideDismissed = dismissed;
        try
        {
            new ConfigLoader().Save(paths.RulesFilePath, rules);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] persist extension guide flag failed: " + ex);
        }
    }

    private void ShowFeedback()
    {
        var existing = Windows.OfType<FeedbackWindow>().FirstOrDefault(window => window.IsLoaded);
        if (existing is not null)
        {
            existing.Activate();
            return;
        }

        var rules = _rules;
        var client = _feedback;
        if (client is null)
        {
            return;
        }

        var window = new FeedbackWindow(
            LocalizationService.Current,
            client,
            CurrentProductVersion(),
            Environment.OSVersion.VersionString,
            Environment.UserName,
            rules?.AuthToken,
            BuildDiagnosticSummary);
        window.Show();
    }

    private string BuildDiagnosticSummary()
    {
        var tail = FeedbackWindow.ReadTail(_paths?.DiagnosticsLogPath, 50);
        string selfCheck = string.Empty;
        try
        {
            var report = _environmentCheck?.Check();
            if (report is not null)
            {
                selfCheck = DescribeEnvironment(report, LocalizationService.Current);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }

        return string.IsNullOrWhiteSpace(selfCheck) ? tail : selfCheck + Environment.NewLine + tail;
    }

    private void ShowTrialExpiredWindow()
    {
        if (_expiredWindow is { IsLoaded: true })
        {
            _expiredWindow.Activate();
            return;
        }

        _expiredWindow = new TrialExpiredWindow(
            LocalizationService.Current,
            ShowFeedback,
            CheckUpdatesInteractiveAsync,
            RequestExit);
        _expiredWindow.Closed += (_, _) => _expiredWindow = null;
        _expiredWindow.Show();
    }

    private void ScheduleSilentUpdateCheck()
    {
        var rules = _rules;
        var lifetime = _lifetime;
        if (rules is null || lifetime is null || !rules.CheckUpdatesOnStartup || string.IsNullOrWhiteSpace(rules.UpdateManifestUrl))
        {
            return;
        }

        var url = rules.UpdateManifestUrl;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), lifetime.Token).ConfigureAwait(false);
                await RunUpdateCheckAsync(url, interactive: false, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 退出时取消等待。
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        });
    }

    private Task CheckUpdatesInteractiveAsync()
    {
        var rules = _rules;
        if (rules is null || string.IsNullOrWhiteSpace(rules.UpdateManifestUrl))
        {
            _expiredWindow?.SetStatus(LocalizationService.Current.Get("Trial.UpdateMissing"));
            return Task.CompletedTask;
        }

        return RunUpdateCheckAsync(rules.UpdateManifestUrl, interactive: true, CancellationToken.None);
    }

    private async Task RunUpdateCheckAsync(string url, bool interactive, CancellationToken cancellationToken)
    {
        UpdateCheckResult result;
        try
        {
            using var service = new UpdateCheckService();
            result = await service.CheckAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (interactive)
            {
                await Dispatcher.InvokeAsync(() => _expiredWindow?.SetStatus(LocalizationService.Current.Get("Trial.UpdateFailed")));
            }

            return;
        }

        if (result.ServerDate is { } serverDate && _trial is not null)
        {
            TrialEvaluation evaluation;
            try
            {
                evaluation = _trial.Evaluate(serverDate);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                evaluation = new TrialEvaluation(TrialStatus.Active, 30, false, false, serverDate, serverDate);
            }

            await Dispatcher.InvokeAsync(() => ApplyTrialEvaluation(evaluation));
        }

        var manifest = result.Manifest;
        if (manifest is null || !UpdateCheckService.IsNewerVersion(CurrentProductVersion(), manifest.Version))
        {
            if (interactive)
            {
                var message = result.Error is null
                    ? LocalizationService.Current.Get("Trial.UpdateNone")
                    : LocalizationService.Current.Get("Trial.UpdateFailed");
                await Dispatcher.InvokeAsync(() => _expiredWindow?.SetStatus(message));
            }

            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            _tray?.ShowUpdateAvailable(manifest.Version, manifest.ChangelogZh, manifest.ChangelogEn, manifest.DownloadUrl);
            if (!interactive)
            {
                return;
            }

            _expiredWindow?.SetStatus(LocalizationService.Current.Format("Trial.UpdateFound", manifest.Version));
            if (!string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(manifest.DownloadUrl) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                }
            }
        });
    }

    private void ApplyTrialEvaluation(TrialEvaluation evaluation)
    {
        if (evaluation.Status == TrialStatus.Expired)
        {
            _trialExpired = true;
        }

        _tray?.SetTrialStatus(evaluation.Status, evaluation.DaysRemaining);
        if (evaluation.Status != TrialStatus.Expired)
        {
            return;
        }

        if (_host is not null)
        {
            var host = _host;
            _ = Task.Run(async () =>
            {
                try
                {
                    await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                }
            });
        }

        _window?.Hide();
        ShowTrialExpiredWindow();
    }

    private static string CurrentProductVersion()
    {
        var version = typeof(App).Assembly.GetName().Version;
        if (version is null)
        {
            return "0.0.1";
        }

        var build = version.Build < 0 ? 0 : version.Build;
        return string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{build}");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.Exception);
        e.Handled = true;
        PresentCrash(e.Exception);
    }

    private void OnDomainUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception ?? new Exception("Unhandled exception");
        var report = WriteCrash(exception);
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                PresentCrashWindow(report);
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                {
                    return;
                }

                PresentCrashWindow(report);
            }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            e.SetObserved();
            WriteCrash(e.Exception);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private void PresentCrash(Exception exception)
    {
        PresentCrashWindow(WriteCrash(exception));
    }

    private string? WriteCrash(Exception exception)
    {
        try
        {
            var directory = _paths?.DataDirectory;
            if (string.IsNullOrWhiteSpace(directory))
            {
                return CrashReportService.BuildReport(
                    exception,
                    CurrentProductVersion(),
                    Environment.OSVersion.VersionString,
                    DateTimeOffset.Now,
                    Environment.UserName,
                    _rules?.AuthToken);
            }

            return CrashReportService.TryWrite(
                exception,
                directory,
                DateTimeOffset.Now,
                CurrentProductVersion(),
                Environment.OSVersion.VersionString,
                Environment.UserName,
                _rules?.AuthToken);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    private void PresentCrashWindow(string? report)
    {
        if (Interlocked.Exchange(ref _crashPromptOpen, 1) == 1)
        {
            return;
        }

        try
        {
            var window = new CrashReportWindow(
                LocalizationService.Current,
                report ?? string.Empty,
                ShowFeedback);
            window.Closed += (_, _) => Interlocked.Exchange(ref _crashPromptOpen, 0);
            window.Show();
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _crashPromptOpen, 0);
            Debug.WriteLine(ex);
        }
    }
}
