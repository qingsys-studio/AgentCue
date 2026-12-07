using System.Globalization;
using System.Text.Json;

namespace AgentCue.Collectors.Diagnostics;

/// <summary>单个 AI 站点在浏览器中的通知授权状态。<c>Setting</c> 为 <c>null</c> 表示未显式配置。</summary>
public readonly record struct SiteAuthorization(string Domain, int? Setting)
{
    /// <summary>Chrome / Edge 的 <c>content_settings</c> 约定：<c>1</c> = 允许。</summary>
    public const int AllowSetting = 1;

    /// <summary>Chrome / Edge 的 <c>content_settings</c> 约定：<c>2</c> = 阻止。</summary>
    public const int BlockSetting = 2;

    public bool IsAllowed => Setting == AllowSetting;

    public bool IsBlocked => Setting == BlockSetting;

    public bool IsUnset => Setting is null;
}

/// <summary>浏览器 <c>Preferences</c> 中 AI 站点通知授权的解析结果（纯数据，不含任何 I/O）。</summary>
public sealed record BrowserPreferenceAnalysis(IReadOnlyList<SiteAuthorization> Sites)
{
    public static readonly BrowserPreferenceAnalysis Empty = new([]);

    public IReadOnlyList<string> AllowedDomains =>
        Sites.Where(site => site.IsAllowed).Select(site => site.Domain).ToArray();

    public IReadOnlyList<string> BlockedDomains =>
        Sites.Where(site => site.IsBlocked).Select(site => site.Domain).ToArray();

    /// <summary>未授权（未配置或明确拒绝）的站点。</summary>
    public IReadOnlyList<string> MissingDomains =>
        Sites.Where(site => !site.IsAllowed).Select(site => site.Domain).ToArray();

    public bool HasAnyAllowed => Sites.Any(site => site.IsAllowed);

    public int AllowedCount => Sites.Count(site => site.IsAllowed);
}

/// <summary>某个浏览器配置文件的通知权限快照。</summary>
public sealed record BrowserAuthorization(
    string BrowserName,
    bool Installed,
    bool PreferencesFound,
    BrowserPreferenceAnalysis Analysis)
{
    /// <summary>该浏览器是否已授权至少一个 AI 站点。</summary>
    public bool HasAnyAllowed => PreferencesFound && Analysis.HasAnyAllowed;
}

/// <summary>Windows「按应用」通知开关状态。<c>null</c> 表示未显式配置（视为启用）。</summary>
public sealed record AppNotificationState(string AppId, bool? Enabled)
{
    public bool IsMuted => Enabled == false;
}

/// <summary>编程智能体钩子挂载结果摘要。</summary>
public sealed record HookStatusSummary(IReadOnlyList<string> Results)
{
    public const string Cursor = "cursor";
    public const string Claude = "claude";
    public const string Codex = "codex";
    public const string OpenCode = "opencode";

    /// <summary>需要展示的钩子名（顺序即引导窗中的展示顺序）。</summary>
    public static readonly IReadOnlyList<string> KnownHooks = [Cursor, Claude, Codex, OpenCode];

    public static readonly HookStatusSummary Empty = new([]);

    public bool IsEnabled(string name) =>
        Results.Contains(name + ":ok", StringComparer.OrdinalIgnoreCase);

    public bool CursorEnabled => IsEnabled(Cursor);

    public bool ClaudeEnabled => IsEnabled(Claude);

    public bool CodexEnabled => IsEnabled(Codex);

    public bool OpenCodeEnabled => IsEnabled(OpenCode);

    public bool AnyEnabled => CursorEnabled || ClaudeEnabled || CodexEnabled || OpenCodeEnabled;

    public int EnabledCount => KnownHooks.Count(IsEnabled);
}

/// <summary>
/// 启动期通知权限自检报告。所有判定基于只读探针结果，不修改任何系统或浏览器状态。
/// </summary>
public sealed record EnvironmentCheckReport(
    bool? SystemToastEnabled,
    AppNotificationState ChromeApp,
    AppNotificationState EdgeApp,
    IReadOnlyList<BrowserAuthorization> Browsers,
    HookStatusSummary Hooks,
    DateTimeOffset CheckedAt)
{
    /// <summary>系统通知总开关被显式关闭（<c>ToastEnabled = 0</c>）。</summary>
    public bool SystemToastDisabled => SystemToastEnabled == false;

    public bool AnyBrowserAuthorizedAiSite => Browsers.Any(browser => browser.HasAnyAllowed);

    public bool AnyHookEnabled => Hooks.AnyEnabled;

    /// <summary>
    /// 是否需要弹出引导（防打扰原则）：
    /// 仅当系统通知总开关被关闭，或所有浏览器都未授权任何 AI 站点且没有任何钩子启用时。
    /// </summary>
    public bool NeedsGuidance =>
        SystemToastDisabled || (!AnyBrowserAuthorizedAiSite && !AnyHookEnabled);

    /// <summary>写入诊断日志的一行摘要。</summary>
    public string ToSummary()
    {
        var browsers = Browsers.Count == 0
            ? "none"
            : string.Join("; ", Browsers.Select(browser =>
                browser.BrowserName
                + "=" + (browser.PreferencesFound
                    ? browser.Analysis.AllowedCount.ToString(CultureInfo.InvariantCulture) + "/"
                      + browser.Analysis.Sites.Count.ToString(CultureInfo.InvariantCulture)
                    : "no-prefs")));

        return "toast=" + Describe(SystemToastEnabled)
            + " chromeApp=" + Describe(ChromeApp.Enabled)
            + " edgeApp=" + Describe(EdgeApp.Enabled)
            + " browsers=[" + browsers + "]"
            + " hooks=" + (Hooks.Results.Count == 0 ? "none" : string.Join(",", Hooks.Results))
            + " needsGuidance=" + (NeedsGuidance ? "yes" : "no");
    }

    private static string Describe(bool? value) => value switch
    {
        true => "on",
        false => "off",
        null => "unset"
    };
}

/// <summary>
/// 只读环境自检：读取 Windows 通知开关与浏览器 <c>Preferences</c>，汇总钩子状态。
/// 所有 I/O 失败（文件缺失、JSON 损坏、注册表不可访问）都静默降级，绝不抛出异常。
/// </summary>
public sealed class NotificationEnvironmentAdvisor
{
    /// <summary>Windows 全局推送开关所在键（相对 HKCU）。</summary>
    public const string PushNotificationsKey = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";

    /// <summary>按应用通知开关所在键（相对 HKCU）。</summary>
    public const string PerAppSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";

    public const string ToastEnabledValueName = "ToastEnabled";
    public const string EnabledValueName = "Enabled";

    /// <summary>Chrome 在 WPN 中注册的 PrimaryId。</summary>
    public const string ChromeAppId = "Chrome";

    /// <summary>Edge Stable 在 WPN 中注册的 PrimaryId。</summary>
    public const string EdgeAppId = "Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App";

    /// <summary>需要检查通知授权的主流 Web AI 站点。</summary>
    public static readonly IReadOnlyList<string> DefaultAiDomains =
    [
        "gemini.google.com",
        "chatgpt.com",
        "claude.ai",
        "chat.deepseek.com"
    ];

    private readonly Func<string, string?, string?> _registryReader;
    private readonly Func<string, string?> _fileReader;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<DateTimeOffset> _clock;

    public NotificationEnvironmentAdvisor(
        Func<string, string?, string?>? registryReader = null,
        Func<string, string?>? fileReader = null,
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null,
        Func<DateTimeOffset>? clock = null)
    {
        _registryReader = registryReader ?? ReadRegistryValue;
        _fileReader = fileReader ?? ReadTextFile;
        _directoryExists = directoryExists ?? Directory.Exists;
        _fileExists = fileExists ?? File.Exists;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Chrome 的用户数据根目录（标准环境变量拼接，不含任何硬编码用户名）。</summary>
    public static string ChromeUserDataRoot =>
        Path.Combine(LocalAppData, "Google", "Chrome", "User Data");

    /// <summary>Edge 的用户数据根目录。</summary>
    public static string EdgeUserDataRoot =>
        Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data");

    public static string ChromePreferencesPath => Path.Combine(ChromeUserDataRoot, "Default", "Preferences");

    public static string EdgePreferencesPath => Path.Combine(EdgeUserDataRoot, "Default", "Preferences");

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// 执行一次完整自检。<paramref name="hookResults"/> 传入 <c>AgentHookIntegrator</c> 的挂载结果
    /// （形如 <c>cursor:ok</c>），缺省视为无钩子。
    /// </summary>
    public EnvironmentCheckReport Check(
        IReadOnlyList<string>? hookResults = null,
        IEnumerable<string>? domains = null)
    {
        var siteDomains = (domains ?? DefaultAiDomains)
            .Where(domain => !string.IsNullOrWhiteSpace(domain))
            .ToArray();

        return new EnvironmentCheckReport(
            ReadToastEnabled(),
            ReadAppState(ChromeAppId),
            ReadAppState(EdgeAppId),
            [
                InspectBrowser("Chrome", ChromeUserDataRoot, ChromePreferencesPath, siteDomains),
                InspectBrowser("Edge", EdgeUserDataRoot, EdgePreferencesPath, siteDomains)
            ],
            new HookStatusSummary(hookResults ?? []),
            _clock());
    }

    private BrowserAuthorization InspectBrowser(
        string name,
        string userDataRoot,
        string preferencesPath,
        IReadOnlyList<string> domains)
    {
        var installed = _directoryExists(userDataRoot);
        string? json = null;
        var found = false;
        try
        {
            if (_fileExists(preferencesPath))
            {
                json = _fileReader(preferencesPath);
                found = json is not null;
            }
        }
        catch (Exception)
        {
            found = false;
        }

        var analysis = found && json is not null
            ? AnalyzeBrowserPreferencesJson(json, domains)
            : BrowserPreferenceAnalysis.Empty;

        return new BrowserAuthorization(name, installed, found, analysis);
    }

    private bool? ReadToastEnabled()
    {
        var raw = SafeRead(PushNotificationsKey, ToastEnabledValueName);
        return ParseToggle(raw);
    }

    private AppNotificationState ReadAppState(string appId)
    {
        var raw = SafeRead(PerAppSettingsKey + @"\" + appId, EnabledValueName);
        return new AppNotificationState(appId, ParseToggle(raw));
    }

    private string? SafeRead(string subKey, string valueName)
    {
        try
        {
            return _registryReader(subKey, valueName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary><c>0</c> → 关闭；<c>1</c> → 开启；缺失/无法解析 → <c>null</c>（视为默认值）。</summary>
    public static bool? ParseToggle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (text.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        return value switch
        {
            0 => false,
            1 => true,
            _ => null
        };
    }

    /// <summary>
    /// 纯逻辑入口：解析浏览器 <c>Preferences</c> JSON 里
    /// <c>profile.content_settings.exceptions.notifications</c> 的站点授权。
    /// 空字符串、非法 JSON、结构缺失均返回不带任何授权的空结果，绝不抛出异常。
    /// </summary>
    public static BrowserPreferenceAnalysis AnalyzeBrowserPreferencesJson(string? json, IEnumerable<string> domains)
    {
        var siteDomains = (domains ?? []).Where(domain => !string.IsNullOrWhiteSpace(domain)).ToArray();
        if (string.IsNullOrWhiteSpace(json) || siteDomains.Length == 0)
        {
            return new BrowserPreferenceAnalysis(Array.Empty<SiteAuthorization>());
        }

        var settings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("profile", out var profile)
                || profile.ValueKind != JsonValueKind.Object
                || !profile.TryGetProperty("content_settings", out var contentSettings)
                || contentSettings.ValueKind != JsonValueKind.Object
                || !contentSettings.TryGetProperty("exceptions", out var exceptions)
                || exceptions.ValueKind != JsonValueKind.Object
                || !exceptions.TryGetProperty("notifications", out var notifications)
                || notifications.ValueKind != JsonValueKind.Object)
            {
                return new BrowserPreferenceAnalysis(
                    siteDomains.Select(domain => new SiteAuthorization(domain, null)).ToArray());
            }

            foreach (var entry in notifications.EnumerateObject())
            {
                var host = ExtractHost(entry.Name);
                if (host.Length == 0 || entry.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!entry.Value.TryGetProperty("setting", out var settingElement))
                {
                    continue;
                }

                var setting = ReadSetting(settingElement);
                if (setting is null)
                {
                    continue;
                }

                // 同一域名可能有多条 pattern（含通配），允许优先。
                if (!settings.TryGetValue(host, out var existing) || setting == SiteAuthorization.AllowSetting)
                {
                    settings[host] = setting.Value;
                }
            }
        }
        catch (Exception)
        {
            return new BrowserPreferenceAnalysis(Array.Empty<SiteAuthorization>());
        }

        var sites = siteDomains
            .Select(domain => new SiteAuthorization(
                domain,
                settings.TryGetValue(domain, out var value) ? value : null))
            .ToArray();

        return new BrowserPreferenceAnalysis(sites);
    }

    private static int? ReadSetting(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetInt32(out var number):
                return number;
            case JsonValueKind.String:
                var text = element.GetString();
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// 从 Chrome 的 permission pattern 中取出主机名，
    /// 例如 <c>https://gemini.google.com:443,*</c> → <c>gemini.google.com</c>。
    /// </summary>
    public static string ExtractHost(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return string.Empty;
        }

        var value = pattern.Trim();

        // 多段 pattern 以逗号分隔，首段是来源。
        var comma = value.IndexOf(',');
        if (comma > 0)
        {
            value = value[..comma];
        }

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }

        if (value.StartsWith("[*.]", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        var port = value.IndexOf(':');
        if (port >= 0)
        {
            value = value[..port];
        }

        return value.Trim().TrimEnd('/').ToLowerInvariant();
    }

    private static string? ReadRegistryValue(string subKey, string? valueName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, writable: false);
        if (key is null)
        {
            return null;
        }

        var value = valueName is null ? key.GetValue(null) : key.GetValue(valueName);
        return value switch
        {
            null => null,
            int number => number.ToString(CultureInfo.InvariantCulture),
            long number => number.ToString(CultureInfo.InvariantCulture),
            string text => text,
            _ => value.ToString()
        };
    }

    private static string? ReadTextFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
