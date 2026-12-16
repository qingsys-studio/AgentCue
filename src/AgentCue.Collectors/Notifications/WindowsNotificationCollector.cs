using System.Globalization;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// Windows 通知总线聚合采集器：启动时按包身份选择引擎，只把关键字命中的新 Toast 转成任务事件。
/// <para>
/// 三重防护：后台任务异常必落盘、自发气泡按文本抑制、已由其他通道覆盖的应用标识按需忽略。
/// </para>
/// </summary>
public sealed class WindowsNotificationCollector : IAgentCollector
{
    private readonly bool _diagnostics;
    private readonly ToastPayloadParser _parser;
    private readonly INotificationFeedProvider _provider;
    private readonly SelfNotificationSuppressor _suppressor;
    private readonly HashSet<string> _ignoredAppIds;
    private readonly HashSet<string> _completedOnlySuppressedAppIds;
    private readonly DesktopHostLocator? _hostLocator;
    private readonly Func<string>? _confirmedResumeSubtitle;
    private readonly INotificationPresenceProbe? _presence;
    private readonly object _trackedGate = new();
    private readonly Dictionary<long, TrackedActionRequired> _tracked = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Task? _presenceLoop;

    public WindowsNotificationCollector(
        RulesConfig rules,
        INotificationFeedProvider? provider = null,
        ToastPayloadParser? parser = null,
        SelfNotificationSuppressor? suppressor = null,
        IEnumerable<string>? ignoredAppIds = null,
        IEnumerable<string>? completedOnlySuppressedAppIds = null,
        DesktopHostLocator? hostLocator = null,
        Func<string>? confirmedResumeSubtitle = null,
        INotificationPresenceProbe? presenceProbe = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _diagnostics = rules.EnableDiagnosticsLog;
        _parser = parser ?? new ToastPayloadParser(ToastPayloadParser.MergeKnownClients(rules.NotificationKeywords));
        _provider = provider ?? ResolveProvider(rules);
        _suppressor = suppressor ?? new SelfNotificationSuppressor();
        _ignoredAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _completedOnlySuppressedAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _hostLocator = hostLocator;
        _confirmedResumeSubtitle = confirmedResumeSubtitle;
        _presence = presenceProbe ?? _provider as INotificationPresenceProbe;
        EngineName = _provider.EngineName;
        IgnoreAppIds(ignoredAppIds);
        SuppressCompletedOnly(completedOnlySuppressedAppIds);
    }

    public string Id => "windows-notification";

    public string EngineName { get; }

    /// <summary>自行发气泡前登记的抑制表，供托盘服务与采集器共用。</summary>
    public SelfNotificationSuppressor SelfSuppressor => _suppressor;

    /// <summary>当前被忽略的应用标识（已被其他通道覆盖，例如已启用的 Cursor 钩子）。</summary>
    public IReadOnlyCollection<string> IgnoredAppIds => _ignoredAppIds;

    /// <summary>只抑制"完成类"通知的应用标识（等待操作类仍然放行）。</summary>
    public IReadOnlyCollection<string> CompletedOnlySuppressedAppIds => _completedOnlySuppressedAppIds;

    public event AgentTaskEventHandler? EventProduced;

    public static INotificationFeedProvider ResolveProvider(RulesConfig rules)
    {
        var winrt = new WinRtNotificationFeedProvider();
        if (winrt.IsAvailable)
        {
            return winrt;
        }

        return new WpnDatabaseNotificationFeedProvider(rules);
    }

    /// <summary>注册需要忽略的应用标识（不区分大小写）。可在运行期随时调用。</summary>
    public void IgnoreAppIds(IEnumerable<string>? appIds)
    {
        if (appIds is null)
        {
            return;
        }

        foreach (var appId in appIds)
        {
            if (string.IsNullOrWhiteSpace(appId))
            {
                continue;
            }

            var trimmed = appId.Trim();
            if (!_ignoredAppIds.Add(trimmed))
            {
                continue;
            }

            DiagnosticLog.Write("notification", "ignore appId=" + trimmed, _diagnostics);
        }
    }

    /// <summary>
    /// 按语义精准抑制：这些应用标识的"完成类"通知会被丢弃，
    /// 但"等待用户操作"（<c>action-required</c>）的通知必须放行。
    /// <para>
    /// 典型场景：Cursor 启用 stop 钩子后，其完成通知会与钩子重复；
    /// 但 Cursor 的审批 / 选择系统提醒没有对应的钩子事件，
    /// 若一并按应用整体屏蔽，用户就再也看不到"等你批准"的弹窗。
    /// </para>
    /// </summary>
    public void SuppressCompletedOnly(IEnumerable<string>? appIds)
    {
        if (appIds is null)
        {
            return;
        }

        foreach (var appId in appIds)
        {
            if (string.IsNullOrWhiteSpace(appId))
            {
                continue;
            }

            var trimmed = appId.Trim();
            if (!_completedOnlySuppressedAppIds.Add(trimmed))
            {
                continue;
            }

            DiagnosticLog.Write("notification", "suppress-completed-only appId=" + trimmed, _diagnostics);
        }
    }

    /// <summary>判断某个应用标识是否只抑制完成类通知。</summary>
    public bool IsCompletedOnlySuppressed(string? appId)
    {
        return MatchesAny(_completedOnlySuppressedAppIds, appId);
    }

    /// <summary>
    /// 应用标识匹配：精确命中，或按子串双向匹配（兼容 <c>Anysphere.Cursor</c> /
    /// <c>Anysphere.Cursor.App</c> 这类包标识形态）。
    /// </summary>
    private static bool MatchesAny(HashSet<string> set, string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId) || set.Count == 0)
        {
            return false;
        }

        var application = appId.Trim();
        if (set.Contains(application))
        {
            return true;
        }

        foreach (var candidate in set)
        {
            if (application.Contains(candidate, StringComparison.OrdinalIgnoreCase)
                || candidate.Contains(application, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>判断某个应用标识是否已被其他通道覆盖。</summary>
    public bool IsIgnored(string? appId)
    {
        return MatchesAny(_ignoredAppIds, appId);
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;
        DiagnosticLog.Write("notification", "engine=" + EngineName, _diagnostics);
        _loop = _provider.StartAsync(OnRawToastAsync, token);
        ObserveBackgroundTask(_loop);
        if (_presence is not null)
        {
            _presenceLoop = PresenceLoopAsync(token);
            ObserveBackgroundTask(_presenceLoop);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var loop = _loop;
        var presence = _presenceLoop;
        _loop = null;
        _presenceLoop = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        await WaitLoopAsync(loop, ct).ConfigureAwait(false);
        await WaitLoopAsync(presence, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 对照当前仍在通知中心里的 Id。已上岛的 action-required 若消失，发出一条同 <c>toast:{id}</c> 的推进事件。
    /// 测试直接调用；生产环境由采集循环周期触发。
    /// </summary>
    public async Task CheckWithdrawnAsync(CancellationToken ct = default)
    {
        if (_presence is null)
        {
            return;
        }

        long[] ids;
        lock (_trackedGate)
        {
            if (_tracked.Count == 0)
            {
                return;
            }

            ids = _tracked.Keys.ToArray();
        }

        IReadOnlyCollection<long> missing;
        try
        {
            missing = await _presence.FindMissingAsync(ids, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("notification", "presence failed: " + ex.Message, _diagnostics);
            return;
        }

        if (missing is null || missing.Count == 0)
        {
            return;
        }

        foreach (var id in missing)
        {
            TrackedActionRequired? tracked;
            lock (_trackedGate)
            {
                if (!_tracked.Remove(id, out tracked))
                {
                    continue;
                }
            }

            EmitResume(tracked!);
        }
    }

    public Task HandleRawToastAsync(RawToastNotification raw, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (IsIgnored(raw.AppId))
        {
            LogHandled(raw, string.Empty, "suppressed=appId");
            return Task.CompletedTask;
        }

        // 自发气泡按文本比对优先判定：托盘气泡的 AUMID 不含产品名，只能靠文本识别。
        var texts = ToastPayloadParser.ExtractTexts(raw.PayloadXml);
        var balloonTitle = texts.Count > 0 ? texts[0] : null;
        var balloonBody = texts.Count > 1 ? string.Join(" ", texts.Skip(1)) : null;
        if (_suppressor.TryConsume(balloonTitle, balloonBody))
        {
            LogHandled(raw, balloonTitle ?? string.Empty, "suppressed=self");
            return Task.CompletedTask;
        }

        var result = _parser.Parse(raw);
        if (result.Kind == ToastMatchKind.SelfNotification)
        {
            LogHandled(raw, string.Empty, "suppressed=self");
            return Task.CompletedTask;
        }

        LogHandled(
            raw,
            result.Toast?.Title ?? string.Empty,
            "hit=" + (result.Kind == ToastMatchKind.Accepted ? "yes" : "no") + " reason=" + result.Reason);

        if (result.Kind != ToastMatchKind.Accepted || result.Toast is null)
        {
            return Task.CompletedTask;
        }

        var toast = result.Toast;

        // 语义精准去重：Cursor 完成类通知与 stop 钩子重复，但审批/选择类通知没有钩子替代，
        // 必须放行；诊断日志里两者用不同标记区分，便于排查"为什么没提醒"。
        var completedOnlySuppressed = IsCompletedOnlySuppressed(raw.AppId);
        var isActionRequired = AgentTaskKind.IsActionRequired(toast.Kind);
        if (completedOnlySuppressed && !isActionRequired)
        {
            LogHandled(raw, toast.Title, "suppressed=cursor-completed");
            return Task.CompletedTask;
        }

        if (completedOnlySuppressed)
        {
            LogHandled(raw, toast.Title, "released=cursor-action-required kind=" + toast.Kind);
        }

        var contextKey = "toast:" + raw.Id.ToString(CultureInfo.InvariantCulture);
        var payload = new Dictionary<string, string>(toast.RoutePayload, StringComparer.Ordinal);
        if (_hostLocator is not null && ToastPayloadParser.IsDesktopClient(toast.SourceId))
        {
            try
            {
                ToastPayloadParser.ApplyDesktopHostAnchor(payload, toast.SourceId, _hostLocator(toast.SourceId));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("notification", "host lookup failed: " + ex.Message, _diagnostics);
            }
        }

        var evt = new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            toast.SourceId,
            contextKey,
            toast.Title,
            string.IsNullOrWhiteSpace(toast.Subtitle) ? null : toast.Subtitle,
            AgentTaskState.Completed,
            raw.ArrivalTime == default ? DateTimeOffset.UtcNow : raw.ArrivalTime,
            toast.RouteType,
            payload,
            AgentTaskKind.Normalize(toast.Kind));
        if (isActionRequired && raw.Id > 0)
        {
            lock (_trackedGate)
            {
                _tracked[raw.Id] = new TrackedActionRequired(toast.SourceId, contextKey, toast.Title);
            }
        }

        try
        {
            EventProduced?.Invoke(this, evt);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("notification", "subscriber failed: " + ex.Message, _diagnostics);
        }

        return Task.CompletedTask;
    }

    private void LogHandled(RawToastNotification raw, string title, string detail)
    {
        var shortTitle = ToastPayloadParser.ShortTitle(title, 30);
        DiagnosticLog.Write(
            "notification",
            "appId=" + (string.IsNullOrWhiteSpace(raw.AppId) ? "-" : raw.AppId)
            + " title=" + (string.IsNullOrWhiteSpace(shortTitle) ? "-" : shortTitle)
            + " " + detail,
            _diagnostics);
    }

    /// <summary>
    /// 把后台任务置为"已观察"，任何未捕获异常都写入诊断日志，绝不让它静默消失。
    /// </summary>
    private void ObserveBackgroundTask(Task task)
    {
        task.ContinueWith(
            faulted =>
            {
                var error = faulted.Exception?.GetBaseException();
                DiagnosticLog.Write(
                    "notification",
                    "engine task faulted: " + (error is null ? "unknown" : error.GetType().Name + ": " + error.Message),
                    _diagnostics);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task OnRawToastAsync(RawToastNotification raw)
    {
        return HandleRawToastAsync(raw, _cts?.Token ?? CancellationToken.None);
    }

    private async Task PresenceLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await CheckWithdrawnAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task WaitLoopAsync(Task? loop, CancellationToken ct)
    {
        if (loop is null)
        {
            return;
        }

        try
        {
            await loop.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("notification", "stop " + ex.Message, _diagnostics);
        }
    }

    private void EmitResume(TrackedActionRequired tracked)
    {
        string subtitle;
        try
        {
            subtitle = _confirmedResumeSubtitle?.Invoke() ?? "已确认，继续执行中";
        }
        catch (Exception)
        {
            subtitle = "已确认，继续执行中";
        }

        if (string.IsNullOrWhiteSpace(subtitle))
        {
            subtitle = "已确认，继续执行中";
        }

        var evt = new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            tracked.SourceId,
            tracked.ContextKey,
            tracked.Title,
            subtitle.Trim(),
            AgentTaskState.Running,
            DateTimeOffset.UtcNow,
            ToastPayloadParser.AppWindowRoute,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["toastResume"] = "1"
            },
            AgentTaskKind.Running);
        DiagnosticLog.Write(
            "notification",
            "withdrawn context=" + tracked.ContextKey + " kind=running",
            _diagnostics);
        try
        {
            EventProduced?.Invoke(this, evt);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("notification", "subscriber failed: " + ex.Message, _diagnostics);
        }
    }

    private sealed record TrackedActionRequired(string SourceId, string ContextKey, string Title);
}
