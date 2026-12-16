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
/// 硬超时默认 250ms：超时后立刻放弃，并且禁止迟到的扫描再去点控件。
/// </summary>
public sealed class SessionNavigator : ISessionNavigator
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(250);

    private readonly Func<IntPtr, CancellationToken, IReadOnlyList<SessionNode>> _scan;

    public SessionNavigator(
        Func<IntPtr, CancellationToken, IReadOnlyList<SessionNode>> scan,
        TimeSpan? timeout = null)
    {
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
        Timeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
    }

    public TimeSpan Timeout { get; }

    public async Task<bool> TryOpenSessionAsync(
        SessionFocusRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.HostHwnd == IntPtr.Zero)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.ConversationTitle)
            && string.IsNullOrWhiteSpace(request.WorkspaceLeaf))
        {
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
            return false;
        }

        try
        {
            return await scan.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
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

    private bool ActivateOnBackground(SessionFocusRequest request, CancellationToken token, AbandonFlag abandoned)
    {
        IReadOnlyList<SessionNode> nodes;
        try
        {
            nodes = _scan(request.HostHwnd, token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (Volatile.Read(ref abandoned.Value) == 1 || token.IsCancellationRequested)
        {
            return false;
        }

        return SessionLocator.TryActivate(nodes, request);
    }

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
