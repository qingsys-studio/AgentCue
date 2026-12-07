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

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public WindowsNotificationCollector(
        RulesConfig rules,
        INotificationFeedProvider? provider = null,
        ToastPayloadParser? parser = null,
        SelfNotificationSuppressor? suppressor = null,
        IEnumerable<string>? ignoredAppIds = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _diagnostics = rules.EnableDiagnosticsLog;
        _parser = parser ?? new ToastPayloadParser(rules.NotificationKeywords);
        _provider = provider ?? ResolveProvider(rules);
        _suppressor = suppressor ?? new SelfNotificationSuppressor();
        _ignoredAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        EngineName = _provider.EngineName;
        IgnoreAppIds(ignoredAppIds);
    }

    public string Id => "windows-notification";

    public string EngineName { get; }

    /// <summary>自行发气泡前登记的抑制表，供托盘服务与采集器共用。</summary>
    public SelfNotificationSuppressor SelfSuppressor => _suppressor;

    /// <summary>当前被忽略的应用标识（已被其他通道覆盖，例如已启用的 Cursor 钩子）。</summary>
    public IReadOnlyCollection<string> IgnoredAppIds => _ignoredAppIds;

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

    /// <summary>判断某个应用标识是否已被其他通道覆盖。</summary>
    public bool IsIgnored(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId) || _ignoredAppIds.Count == 0)
        {
            return false;
        }

        var application = appId.Trim();
        if (_ignoredAppIds.Contains(application))
        {
            return true;
        }

        // 兼容包标识形态：Microsoft.xxx!App、Anysphere.Cursor.App 等按子串匹配。
        foreach (var ignored in _ignoredAppIds)
        {
            if (application.Contains(ignored, StringComparison.OrdinalIgnoreCase)
                || ignored.Contains(application, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var loop = _loop;
        _loop = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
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
        var contextKey = "toast:" + raw.Id.ToString(CultureInfo.InvariantCulture);
        var evt = new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            toast.SourceId,
            contextKey,
            toast.Title,
            string.IsNullOrWhiteSpace(toast.Subtitle) ? null : toast.Subtitle,
            AgentTaskState.Completed,
            raw.ArrivalTime == default ? DateTimeOffset.UtcNow : raw.ArrivalTime,
            toast.RouteType,
            new Dictionary<string, string>(toast.RoutePayload, StringComparer.Ordinal));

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
}
