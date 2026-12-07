using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

/// <summary>
/// 一个可见顶层窗口。<paramref name="ProcessId"/> 用于终端多开时的精确区分，
/// 默认 <c>0</c> 表示"未知"，相关逻辑需容忍这种情况。
/// </summary>
public readonly record struct DesktopWindow(IntPtr Hwnd, string Title, string ProcessName, int ProcessId = 0);

public sealed class WorkspaceWindowActivator : ITargetActivator
{
    private readonly Func<IReadOnlyList<DesktopWindow>> _enumerateWindows;
    private readonly Func<IntPtr, bool> _activate;

    public WorkspaceWindowActivator(
        Func<IReadOnlyList<DesktopWindow>>? enumerateWindows = null,
        Func<IntPtr, bool>? activate = null)
    {
        _enumerateWindows = enumerateWindows ?? EnumerateRealWindows;
        _activate = activate ?? Win32Native.TryRestoreAndForeground;
    }

    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, "workspace", StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();
        var hwnd = SelectWindow(_enumerateWindows(), payload);
        if (hwnd == IntPtr.Zero)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_activate(hwnd));
    }

    public static IntPtr SelectWindow(IReadOnlyList<DesktopWindow> windows, IReadOnlyDictionary<string, string> payload)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.TryGetValue("workspacePath", out var path))
        {
            return IntPtr.Zero;
        }

        var folder = LeafName(path);
        if (folder.Length == 0)
        {
            return IntPtr.Zero;
        }

        var requiredProcess = RequiredProcess(Read(payload, "windowHint"), Read(payload, "sourceId") ?? Read(payload, "SourceId"));
        var candidates = new List<DesktopWindow>();
        foreach (var window in windows)
        {
            if (window.Hwnd == IntPtr.Zero || IsExplorer(window.ProcessName))
            {
                continue;
            }

            if (requiredProcess is not null
                && !window.ProcessName.Equals(requiredProcess, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidates.Add(window);
        }

        if (candidates.Count == 0)
        {
            return IntPtr.Zero;
        }

        DesktopWindow? best = null;
        var bestScore = 0;
        foreach (var window in candidates)
        {
            var score = ScoreTitle(window.Title, folder);
            if (score > bestScore)
            {
                bestScore = score;
                best = window;
            }
        }

        if (bestScore > 0 && best is not null)
        {
            return best.Value.Hwnd;
        }

        if (requiredProcess is not null && candidates.Count == 1)
        {
            return candidates[0].Hwnd;
        }

        return IntPtr.Zero;
    }

    private static IReadOnlyList<DesktopWindow> EnumerateRealWindows()
    {
        return Win32Native.GetVisibleTopLevelWindows()
            .Select(window => new DesktopWindow(window.Hwnd, window.Title, window.ProcessName))
            .ToArray();
    }

    private static string? RequiredProcess(string? windowHint, string? sourceId)
    {
        if (!string.IsNullOrWhiteSpace(windowHint))
        {
            return windowHint.Trim();
        }

        if (string.Equals(sourceId, "cursor", StringComparison.OrdinalIgnoreCase))
        {
            return "Cursor";
        }

        return null;
    }

    private static int ScoreTitle(string title, string folder)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        if (title.Contains(" - " + folder + " - ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith(folder + " - ", StringComparison.OrdinalIgnoreCase)
            || title.EndsWith(" - " + folder, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (title.Contains(folder, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static bool IsExplorer(string processName)
    {
        return processName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Read(IReadOnlyDictionary<string, string> payload, string key)
    {
        return payload.TryGetValue(key, out var value) ? value : null;
    }

    private static string LeafName(string path)
    {
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return Path.GetFileName(trimmed);
    }
}
