using System.IO;
using AgentCue.Collectors.Hooks;
using AgentCue.Collectors.Http;
using AgentCue.Collectors.Notifications;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;

namespace AgentCue.App.Services;

internal sealed class CollectorHostService : IAsyncDisposable
{
    /// <summary>
    /// Cursor 已由 Stop 钩子的 <c>--emit</c> 通道覆盖时，需要忽略其系统 Toast，
    /// 否则同一次任务完成会同时产生 HTTP 事件与通知事件（重复提醒）。
    /// </summary>
    internal const string CursorPrimaryId = "Anysphere.Cursor";

    private const string CursorHookEnabledResult = "cursor:ok";

    private const string AntigravityHookEnabledResult = "antigravity:ok";

    /// <summary>Antigravity 桌面端通知的 AUMID。实机诊断日志里就是这个值。</summary>
    internal const string AntigravityPrimaryId = "electron.app.Antigravity";

    private readonly TaskQueueEngine _engine;
    private readonly List<IAgentCollector> _collectors;
    private readonly HttpHookCollector _httpHook;
    private readonly WindowsNotificationCollector _notification;
    private readonly bool _diagnostics;
    private readonly string _openCodePermissionTitle;
    private IReadOnlyList<string> _hookResults = [];
    private int _stopped;
    private CancellationTokenSource? _pruneCts;
    private Task? _pruneLoop;

    public CollectorHostService(
        TaskQueueEngine engine,
        RulesConfig rules,
        INotificationFeedProvider? feed = null,
        string? openCodePermissionTitle = null,
        Func<string>? confirmedResumeSubtitle = null,
        DesktopHostLocator? hostLocator = null,
        IBrowserPairingPrompt? browserPairingPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(rules);
        _engine = engine;
        _diagnostics = rules.EnableDiagnosticsLog;
        _openCodePermissionTitle = string.IsNullOrWhiteSpace(openCodePermissionTitle)
            ? "OpenCode 等待确认"
            : openCodePermissionTitle;
        var locator = hostLocator ?? DesktopHostLookup.Locate;
        _notification = feed is null
            ? new WindowsNotificationCollector(
                rules,
                hostLocator: locator,
                confirmedResumeSubtitle: confirmedResumeSubtitle)
            : new WindowsNotificationCollector(
                rules,
                feed,
                hostLocator: locator,
                confirmedResumeSubtitle: confirmedResumeSubtitle);
        _httpHook = new HttpHookCollector(rules, browserPairingPrompt);
        _collectors =
        [
            _httpHook,
            _notification
        ];
        foreach (var collector in _collectors)
        {
            collector.EventProduced += OnEventProduced;
        }
    }

    /// <summary>向指定浏览器扩展实例派发精确切标签页指令。</summary>
    public bool TryDispatchBrowserFocus(string clientId, int tabId, int? windowId)
    {
        return _httpHook.TryDispatchBrowserFocus(clientId, tabId, windowId);
    }

    public string NotificationEngine => _notification.EngineName;

    /// <summary>托盘气泡与通知采集器共用的自发通知登记表。</summary>
    public SelfNotificationSuppressor SelfSuppressor => _notification.SelfSuppressor;

    /// <summary>当前被忽略的应用标识（已被钩子通道覆盖）。</summary>
    public IReadOnlyCollection<string> IgnoredAppIds => _notification.IgnoredAppIds;

    /// <summary>最近一次钩子集成结果（形如 <c>cursor:ok</c>）。</summary>
    public IReadOnlyList<string> HookResults => _hookResults;

    /// <summary>
    /// 浏览器扩展最近是否活跃过。供"扩展安装引导"窗展示连接状态。
    /// 采集器未启动时返回 <c>null</c>（无法判断），而不是谎报未连接。
    /// </summary>
    public bool? IsBrowserExtensionActive()
    {
        return _httpHook.IsExtensionRecentlyActive();
    }

    /// <summary>
    /// 重新执行一次幂等钩子集成（语言切换后刷新 OpenCode 插件文案用）。
    /// 不重启采集器，只更新挂载结果，供自检窗展示最新状态。
    /// </summary>
    public IReadOnlyList<string> RefreshHooks(string permissionTitle)
    {
        var results = IntegrateHooks(_diagnostics, null, permissionTitle);
        _hookResults = results;
        foreach (var result in results)
        {
            DiagnosticLog.Write("hook", "refresh " + result, _diagnostics);
        }

        return results;
    }

    /// <summary>
    /// 幂等集成各 AI 客户端钩子，返回每项结果（<c>cursor:ok</c> / <c>codex:skipped</c> 等）。
    /// <para>
    /// 写入钩子的可执行文件路径必须是安装目录下的 <c>AgentCue.App.exe</c>
    /// （<see cref="AppPaths.ExecutableDirectory"/>），而不是数据目录；
    /// 而 <c>--emit</c> 会自行经 <see cref="AppPaths"/> 找回同一份配置，二者不会错位。
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> IntegrateHooks(
        bool diagnosticsEnabled,
        string? executableDirectory = null,
        string? openCodePermissionTitle = null)
    {
        var results = new List<string>();
        try
        {
            var root = string.IsNullOrWhiteSpace(executableDirectory)
                ? AppPaths.Current.ExecutableDirectory
                : executableDirectory;
            var exe = Path.Combine(root, "AgentCue.App.exe");
            if (!File.Exists(exe))
            {
                exe = Environment.ProcessPath ?? exe;
            }

            var integrator = new AgentHookIntegrator(
                exe,
                log: message => DiagnosticLog.Write("hook", message, diagnosticsEnabled),
                diagnosticsEnabled: diagnosticsEnabled,
                permissionTitle: openCodePermissionTitle);
            results.AddRange(integrator.RunAll());
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("hook", "integration failed: " + ex.Message, diagnosticsEnabled);
        }

        return results;
    }

    /// <summary>
    /// 根据钩子集成结果调整通知去重策略：仅当 Cursor 钩子确实启用时，
    /// 才抑制其<em>完成类</em>系统 Toast。
    /// <para>
    /// 这里刻意不用"整应用屏蔽"：Cursor 弹出的审批 / 选择提醒没有对应的钩子事件，
    /// 一旦按应用整体忽略，用户就永远收不到"等你确认"的系统提醒。
    /// 因此只压制 <c>completed</c>，<c>action-required</c> 全部放行。
    /// </para>
    /// </summary>
    /// <param name="notification">目标采集器。</param>
    /// <param name="hookResults">钩子集成结果（形如 <c>cursor:ok</c>）。</param>
    /// <param name="diagnosticsEnabled">
    /// 是否写诊断日志。<b>默认 <c>false</c></b>：本方法的语义（去重策略装配）与日志无关，
    /// 默认关闭可保证任何测试调用都不会向真实 <c>%LOCALAPPDATA%</c> 落盘。
    /// 生产路径必须显式传入配置项。
    /// </param>
    internal static void ApplyHookDeduplication(
        WindowsNotificationCollector notification,
        IReadOnlyList<string> hookResults,
        bool diagnosticsEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(hookResults);
        if (hookResults.Contains(CursorHookEnabledResult, StringComparer.Ordinal))
        {
            notification.SuppressCompletedOnly([CursorPrimaryId]);
            DiagnosticLog.Write(
                "notification",
                "cursor hook active: suppress completed toasts only, action-required toasts are released",
                diagnosticsEnabled);
        }
        else
        {
            DiagnosticLog.Write("notification", "cursor hook inactive, wpn fallback enabled", diagnosticsEnabled);
        }

        if (!hookResults.Contains(AntigravityHookEnabledResult, StringComparer.Ordinal))
        {
            return;
        }

        notification.SuppressCompletedOnly([AntigravityPrimaryId]);
        DiagnosticLog.Write(
            "notification",
            "antigravity hook active: suppress completed toasts only, action-required toasts are released",
            diagnosticsEnabled);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        // OpenCode 插件的确认提示标题跟随界面语言，因此每次启动都按当前语言生成。
        var hookResults = IntegrateHooks(_diagnostics, null, _openCodePermissionTitle);
        _hookResults = hookResults;
        foreach (var result in hookResults)
        {
            DiagnosticLog.Write("hook", result, _diagnostics);
        }

        // 生产路径显式透传配置开关：关闭诊断时不得向真实数据目录写日志。
        ApplyHookDeduplication(_notification, hookResults, _diagnostics);
        if (_pruneLoop is null)
        {
            StartRunningPruneLoop();
        }

        var started = new List<IAgentCollector>();
        try
        {
            foreach (var collector in _collectors)
            {
                await collector.StartAsync(ct).ConfigureAwait(false);
                started.Add(collector);
            }
        }
        catch
        {
            for (var i = started.Count - 1; i >= 0; i--)
            {
                await started[i].StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        await StopRunningPruneLoopAsync().ConfigureAwait(false);

        for (var i = _collectors.Count - 1; i >= 0; i--)
        {
            var collector = _collectors[i];
            collector.EventProduced -= OnEventProduced;
            try
            {
                await collector.StopAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("host", "stop " + collector.Id + " failed: " + ex.Message, _diagnostics);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync(CancellationToken.None));
    }

    /// <summary>
    /// 每 60 秒清一次滞留超过 10 分钟的 running 卡片。启动时先清一次，避免上次中断留下的僵尸再多等一分钟。
    /// </summary>
    private void StartRunningPruneLoop()
    {
        _pruneCts = new CancellationTokenSource();
        var token = _pruneCts.Token;
        _pruneLoop = Task.Run(() => PruneRunningLoopAsync(token), CancellationToken.None);
    }

    private async Task PruneRunningLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _engine.PruneStaleRunning(TaskQueueEngine.DefaultRunningTtl, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("queue", "prune running failed: " + ex.Message, _diagnostics);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task StopRunningPruneLoopAsync()
    {
        var loop = _pruneLoop;
        _pruneCts?.Cancel();
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _pruneCts?.Dispose();
        _pruneCts = null;
        _pruneLoop = null;
    }

    private void OnEventProduced(object? sender, AgentTaskEvent evt)
    {
        _ = EnqueueAsync(evt);
    }

    private async Task EnqueueAsync(AgentTaskEvent evt)
    {
        try
        {
            await _engine.EnqueueEventAsync(evt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("host", "enqueue failed: " + ex.Message, _diagnostics);
        }
    }
}
