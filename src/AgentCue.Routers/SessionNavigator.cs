using System.Diagnostics;
using System.Globalization;
using AgentCue.Core.Models;

namespace AgentCue.Routers;

/// <summary>一级窗口置顶之后，继续切入具体对话或终端标签。</summary>
public interface ISessionNavigator
{
    Task<bool> TryOpenSessionAsync(SessionFocusRequest request, CancellationToken cancellationToken = default);

    /// <summary>只读查询当前选中的标签或对话标题。扫描在后台线程执行，超过 <see cref="SessionNavigator.DefaultTimeout"/> 即放弃。</summary>
    string? TryGetActiveSessionTitle(IntPtr hwnd);
}

/// <summary>二级穿透要用的宿主窗口、进程名、对话指纹和工作区目录名。</summary>
public sealed record SessionFocusRequest(
    IntPtr HostHwnd,
    string? ProcessName,
    string? ConversationTitle,
    string? WorkspaceLeaf)
{
    public static SessionFocusRequest? FromEvent(
        AgentTaskEvent evt,
        Func<IntPtr, bool> isLive,
        Func<IntPtr> foreground)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ArgumentNullException.ThrowIfNull(isLive);
        ArgumentNullException.ThrowIfNull(foreground);

        var hwnd = ReadLive(evt, AgentTaskEvent.HostHwndKey, isLive);
        if (hwnd == IntPtr.Zero)
        {
            hwnd = ReadLive(evt, "hwnd", isLive);
        }

        if (hwnd == IntPtr.Zero)
        {
            var current = foreground();
            if (current != IntPtr.Zero && isLive(current))
            {
                hwnd = current;
            }
        }

        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        var title = ReadText(evt, AgentTaskEvent.ConversationTitleKey);
        var leaf = SessionLocator.WorkspaceLeaf(ReadText(evt, "workspacePath"));
        if (title is null && leaf is null)
        {
            return null;
        }

        var process = ReadText(evt, "windowHint") ?? NullIfBlank(evt.SourceId);
        return new SessionFocusRequest(hwnd, process, title, leaf);
    }

    private static IntPtr ReadLive(AgentTaskEvent evt, string key, Func<IntPtr, bool> isLive)
    {
        if (!evt.RoutePayload.TryGetValue(key, out var text)
            || !HwndWindowActivator.TryParseHwnd(text, out var hwnd)
            || !isLive(hwnd))
        {
            return IntPtr.Zero;
        }

        return hwnd;
    }

    private static string? ReadText(AgentTaskEvent evt, string key)
    {
        if (evt.RoutePayload.TryGetValue(key, out var value))
        {
            return NullIfBlank(value);
        }

        return null;
    }

    private static string? NullIfBlank(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>
/// 会话穿透调度。树扫描由调用方注入（生产环境是 UIA，测试是抽象节点）。
/// 硬超时默认 600ms，扫描在线程池执行：超时后立刻放弃，并且禁止迟到的扫描再去点控件。
/// 诊断委托只在生产环境注入；单元测试默认不写诊断文件。
/// </summary>
public sealed class SessionNavigator : ISessionNavigator
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(600);

    private readonly Func<IntPtr, CancellationToken, IReadOnlyList<SessionNode>> _scan;
    private readonly Action<string>? _log;

    public SessionNavigator(
        Func<IntPtr, CancellationToken, IReadOnlyList<SessionNode>> scan,
        TimeSpan? timeout = null,
        Action<string>? log = null)
    {
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
        _log = log;
        Timeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
    }

    public TimeSpan Timeout { get; }

    public async Task<bool> TryOpenSessionAsync(
        SessionFocusRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = Stopwatch.GetTimestamp();
        if (request.HostHwnd == IntPtr.Zero)
        {
            Log(request, 0, Elapsed(started), "skipped", []);
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.ConversationTitle)
            && string.IsNullOrWhiteSpace(request.WorkspaceLeaf))
        {
            Log(request, 0, Elapsed(started), "skipped", []);
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var abandoned = new AbandonFlag();
        var scan = Task.Run(() => ActivateOnBackground(request, timeout.Token, abandoned), CancellationToken.None);
        var gate = Task.Delay(Timeout, CancellationToken.None);
        var finished = await Task.WhenAny(scan, gate).ConfigureAwait(false);
        if (finished != scan)
        {
            Volatile.Write(ref abandoned.Value, 1);
            timeout.Cancel();
            Observe(scan);
            Log(request, 0, Elapsed(started), "timeout", []);
            return false;
        }

        try
        {
            var result = await scan.ConfigureAwait(false);
            Log(request, result.Nodes, Elapsed(started), result.Outcome, result.Candidates);
            return result.Activated;
        }
        catch (OperationCanceledException)
        {
            Log(request, 0, Elapsed(started), "timeout", []);
            return false;
        }
        catch (Exception)
        {
            Log(request, 0, Elapsed(started), "no-match", []);
            return false;
        }
    }

    public string? TryGetActiveSessionTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        using var timeout = new CancellationTokenSource(Timeout);
        var abandoned = new AbandonFlag();
        var scan = Task.Run(() =>
        {
            try
            {
                var nodes = _scan(hwnd, timeout.Token);
                if (Volatile.Read(ref abandoned.Value) == 1 || timeout.IsCancellationRequested)
                {
                    return null;
                }

                return SessionLocator.ReadActiveTitle(nodes);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }, CancellationToken.None);

        if (!scan.Wait(Timeout))
        {
            Volatile.Write(ref abandoned.Value, 1);
            timeout.Cancel();
            Observe(scan);
            return null;
        }

        try
        {
            return scan.Result;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private NavResult ActivateOnBackground(SessionFocusRequest request, CancellationToken token, AbandonFlag abandoned)
    {
        IReadOnlyList<SessionNode> nodes;
        try
        {
            nodes = _scan(request.HostHwnd, token);
        }
        catch (OperationCanceledException)
        {
            return new NavResult(false, 0, "timeout", []);
        }
        catch (Exception)
        {
            return new NavResult(false, 0, "no-match", []);
        }

        if (Volatile.Read(ref abandoned.Value) == 1 || token.IsCancellationRequested)
        {
            return new NavResult(false, nodes.Count, "timeout", []);
        }

        var match = SessionLocator.Inspect(nodes, request);
        return new NavResult(match.Activated, nodes.Count, match.Outcome, match.Candidates);
    }

    private void Log(
        SessionFocusRequest request,
        int nodes,
        long elapsedMs,
        string outcome,
        IReadOnlyList<string> candidates)
    {
        if (_log is null)
        {
            return;
        }

        var query = string.IsNullOrWhiteSpace(request.ConversationTitle)
            ? request.WorkspaceLeaf
            : request.ConversationTitle;
        var line = "[uia] session-nav proc="
            + (string.IsNullOrWhiteSpace(request.ProcessName) ? "-" : request.ProcessName.Trim())
            + " hwnd=" + request.HostHwnd.ToInt64().ToString(CultureInfo.InvariantCulture)
            + " query=\"" + Sanitize(query) + "\""
            + " nodes=" + nodes.ToString(CultureInfo.InvariantCulture)
            + " elapsedMs=" + elapsedMs.ToString(CultureInfo.InvariantCulture)
            + " outcome=" + outcome;
        if (outcome is "no-match" or "ambiguous" && candidates.Count > 0)
        {
            var shown = new List<string>(5);
            for (var i = 0; i < candidates.Count && shown.Count < 5; i++)
            {
                shown.Add(Truncate(candidates[i], 24));
            }

            line += " candidates=\"" + string.Join(" | ", shown) + "\"";
        }

        try
        {
            _log(line);
        }
        catch (Exception)
        {
            // 诊断回调失败不能影响穿透本身。
        }
    }

    private static long Elapsed(long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        var ms = (long)elapsed.TotalMilliseconds;
        return ms < 0 ? 0 : ms;
    }

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = value.Trim().Replace("\"", "'", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
        return Truncate(text, 80);
    }

    private static string Truncate(string value, int max)
    {
        var text = value.Trim();
        return text.Length <= max ? text : text[..max];
    }

    private readonly record struct NavResult(
        bool Activated,
        int Nodes,
        string Outcome,
        IReadOnlyList<string> Candidates);

    private sealed class AbandonFlag
    {
        public int Value;
    }

    private static void Observe(Task scan)
    {
        _ = scan.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }
}
