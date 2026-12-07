using System.Globalization;
using AgentCue.Core.Abstractions;

namespace AgentCue.Routers;

public sealed class HwndWindowActivator : ITargetActivator
{
    public bool CanHandle(string routeType)
    {
        return string.Equals(routeType, "hwnd", StringComparison.OrdinalIgnoreCase);
    }

    public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();
        if (!payload.TryGetValue("hwnd", out var text) || !TryParseHwnd(text, out var hwnd))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(Win32Native.TryRestoreAndForeground(hwnd));
    }

    private static bool TryParseHwnd(string text, out IntPtr hwnd)
    {
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            hwnd = new IntPtr(hex);
            return true;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            hwnd = new IntPtr(number);
            return true;
        }

        hwnd = IntPtr.Zero;
        return false;
    }
}
