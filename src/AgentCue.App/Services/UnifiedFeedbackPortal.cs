using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace AgentCue.App.Services;

/// <summary>
/// 统一反馈平台入口：拼装公开提交页 URL，并用系统默认浏览器打开。
/// 打开失败只记诊断，不向调用方抛异常。
/// </summary>
public static class UnifiedFeedbackPortal
{
    public const string BaseUrl = "https://feedback.qingsys.com/";

    public const string ProductId = "agentcue";

    public const string WindowsPlatform = "windows";

    /// <summary>反馈平台只接受 <c>zh</c> / <c>en</c>。</summary>
    public static string ResolveLang(LocalizationService? localization = null)
    {
        var l10n = localization ?? LocalizationService.Current;
        return l10n.IsChinese ? "zh" : "en";
    }

    /// <summary>
    /// 读取当前程序集版本。优先 <see cref="AssemblyInformationalVersionAttribute"/>，
    /// 若含 <c>+gitHash</c> 元数据则截成纯版本号。
    /// </summary>
    public static string ReadProductVersion(Assembly? assembly = null)
    {
        try
        {
            assembly ??= typeof(UnifiedFeedbackPortal).Assembly;
            var informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            var normalized = NormalizeVersion(informational);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }

            var version = assembly.GetName().Version;
            if (version is not null)
            {
                var build = version.Build < 0 ? 0 : version.Build;
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{version.Major}.{version.Minor}.{build}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] read product version failed: " + ex);
        }

        return "0.0.0";
    }

    /// <summary>去掉 <c>+</c> 及其后的构建元数据，只保留纯版本号。</summary>
    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var value = raw.Trim();
        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            value = value[..plus];
        }

        return value.Trim();
    }

    public static string BuildUrl(string? version, string? lang, string platform = WindowsPlatform)
    {
        var safeVersion = NormalizeVersion(version);
        if (string.IsNullOrWhiteSpace(safeVersion))
        {
            safeVersion = "0.0.0";
        }

        var safeLang = string.Equals(lang, "zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
        var safePlatform = string.IsNullOrWhiteSpace(platform) ? WindowsPlatform : platform.Trim();
        return BaseUrl
            + "?product=" + Uri.EscapeDataString(ProductId)
            + "&version=" + Uri.EscapeDataString(safeVersion)
            + "&platform=" + Uri.EscapeDataString(safePlatform)
            + "&lang=" + Uri.EscapeDataString(safeLang);
    }

    public static string BuildCurrentUrl(LocalizationService? localization = null)
    {
        return BuildUrl(ReadProductVersion(), ResolveLang(localization), WindowsPlatform);
    }

    /// <summary>用系统默认浏览器打开统一反馈页。失败返回 <c>false</c>，不抛异常。</summary>
    public static bool TryOpen(LocalizationService? localization = null)
    {
        return TryOpenUrl(BuildCurrentUrl(localization));
    }

    public static bool TryOpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] open unified feedback failed: " + ex);
            return false;
        }
    }
}
