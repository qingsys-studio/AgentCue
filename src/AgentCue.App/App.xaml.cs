using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using AgentCue.Core.Config;
using AgentCue.Core.Engine;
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
    private bool _exitRequested;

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

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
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

    private static string? SafeReadStdin()
    {
        try
        {
            return Console.In.ReadToEnd();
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

            // 语言必须在任何界面构造之前就位，否则首帧会闪一下默认语言。
            // SetLanguage 内部会归一化（"klingon" → "auto"）并写回配置，
            // 因此手工改坏的 rules.json 会在下次启动时自愈。
            var localization = LocalizationService.Current;
            localization.SetLanguage(rules.Language);

            var engine = new TaskQueueEngine(new JsonFileQueueStore(paths.QueueSnapshotPath), rules);
            var router = new TaskRouter(
            [
                new HwndWindowActivator(),
                new WorkspaceWindowActivator(),
                new AppWindowActivator(
                    tabSwitcher: new BrowserTabUiaSwitcher(diagnosticsEnabled: rules.EnableDiagnosticsLog)),
                new TerminalWindowActivator()
            ]);
            var viewModel = new IslandViewModel(engine, Dispatcher, router, localization: localization);
            await engine.InitializeAsync().ConfigureAwait(true);
            viewModel.Sync(engine.GetSnapshot());

            _viewModel = viewModel;
            _host = new CollectorHostService(
                engine,
                rules,
                openCodePermissionTitle: localization.Get("Hook.PermissionTitle"));
            await _host.StartAsync(CancellationToken.None).ConfigureAwait(true);
            _window = new MainWindow(viewModel);
            MainWindow = _window;
            _environmentCheck = new EnvironmentSelfCheckService(
                new NotificationEnvironmentAdvisor(),
                () => _host.HookResults,
                rules.EnableDiagnosticsLog,
                localization);
            _tray = new TrayIconService(
                viewModel,
                _window,
                RequestExit,
                _host.SelfSuppressor,
                _environmentCheck,
                localization);
            _window.Show();
            RunStartupEnvironmentCheck();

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

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Debug.WriteLine(e.Exception);
        e.Handled = true;
    }
}
