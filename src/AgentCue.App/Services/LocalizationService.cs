using System.ComponentModel;
using System.Globalization;
using System.IO;
using AgentCue.Core.Config;
using AgentCue.Core.Storage;

namespace AgentCue.App.Services;

/// <summary>
/// 轻量界面本地化服务：内置 zh-CN / en-US 两套完整字符串字典，
/// 支持 <c>auto</c>（跟随 <see cref="CultureInfo.CurrentUICulture"/>）与运行期即时切换。
/// <para>
/// 不引入任何第三方本地化框架：字典是普通 <see cref="Dictionary{TKey,TValue}"/>，
/// 切换时直接把新的 <c>Language</c> 写回 <see cref="AppPaths.RulesFilePath"/>，
/// 再触发 <see cref="LanguageChanged"/> 让各界面重建文案。
/// </para>
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    /// <summary>跟随系统。</summary>
    public const string Auto = "auto";

    public const string ChineseSimplified = "zh-CN";

    public const string English = "en-US";

    /// <summary>新配置文件写入的默认值。</summary>
    public const string DefaultLanguage = Auto;

    private static readonly Lazy<LocalizationService> Shared = new(
        () => CreateDefault(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>zh-CN 字典。与 <see cref="EnUsCatalog"/> 的键集合必须完全一致。</summary>
    private static readonly IReadOnlyDictionary<string, string> ZhCnCatalog =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ---- 灵动岛 ----
            ["Island.Header"] = "待处理任务 ({0})",
            ["Island.ClearAll"] = "全部清空",
            ["Island.Dismiss"] = "忽略",
            ["Island.CardDefaultSubtitle"] = "任务已完成",
            ["Island.CardActionRequiredSubtitle"] = "等待你的确认",
            ["Island.IdleHint"] = "暂无待办 · 正在监听",
            ["Island.PillHint"] = "点击展开待办列表",
            ["Island.TargetClosed"] = "目标窗口已关闭",

            // ---- 任务状态 ----
            ["State.Running"] = "运行",
            ["State.Completed"] = "完成",
            ["State.Failed"] = "失败",
            ["State.ActionRequired"] = "等待确认",

            // ---- 托盘菜单 ----
            ["Tray.Tooltip"] = "AgentCue",
            ["Tray.ToggleIsland"] = "显示 / 隐藏灵动岛",
            ["Tray.EnvironmentCheck"] = "环境与权限自检",
            ["Tray.ClearAll"] = "清空所有待办",
            ["Tray.AutoStart"] = "开机自启动",
            ["Tray.SendTest"] = "发送测试提醒",
            ["Tray.OpenConfig"] = "打开配置目录",
            ["Tray.OpenDiagnostics"] = "查看诊断日志",
            ["Tray.Exit"] = "退出 AgentCue",
            ["Tray.Language"] = "语言",
            ["Tray.LanguageAuto"] = "跟随系统",
            ["Tray.LanguageChinese"] = "简体中文",
            ["Tray.LanguageEnglish"] = "English",

            // ---- 气泡 ----
            ["Balloon.AgentCue"] = "AgentCue",
            ["Balloon.AutoStartOn"] = "已开启开机自启动",
            ["Balloon.AutoStartOff"] = "已关闭开机自启动",
            ["Balloon.AutoStartFailed"] = "无法修改开机自启动",
            ["Balloon.TestSent"] = "已发送测试提醒",
            ["Balloon.OpenLogFailed"] = "无法打开诊断日志",
            ["Balloon.StartupGuidance"] = "有通知通道尚未开启，点击查看如何接入",
            ["Balloon.LanguageSwitched"] = "界面语言已切换为 {0}",

            // ---- 钩子 ----
            ["Hook.PermissionTitle"] = "OpenCode 等待确认",

            // ---- 环境与权限自检窗 ----
            ["Setup.Title"] = "AgentCue · 环境与权限自检",
            ["Setup.HeadlineNeedsGuidance"] = "还有若干通知通道未开启",
            ["Setup.HeadlineReady"] = "通知通道已就绪",
            ["Setup.SubheadlineNeedsGuidance"] = "开启下列项目后，Cursor、WorkBuddy 与 Web AI 的完成提醒会自动汇聚到灵动岛。",
            ["Setup.SubheadlineReady"] = "无需任何操作，AgentCue 正在后台监听所有已启用的通道。",
            ["Setup.CheckedAt"] = "检测时间 {0}",
            ["Setup.Recheck"] = "重新检测",
            ["Setup.OpenWindowsSettings"] = "打开 Windows 通知设置",
            ["Setup.Footer"] = "本页仅在本地读取系统与浏览器配置，不会修改任何设置。",
            ["Setup.StatusReady"] = "就绪",
            ["Setup.StatusPending"] = "待开启",
            ["Setup.SystemHeading"] = "Windows 系统通知",
            ["Setup.SystemDescription"] = "系统通知总开关与按应用通知必须允许，AgentCue 才能接收 Toast。",
            ["Setup.BrowserHeading"] = "浏览器 Web AI 站点",
            ["Setup.BrowserDescription"] = "在对应 AI 网页地址栏左侧开启「通知 → 允许」后即可自动接入，无需安装插件。",
            ["Setup.HookHeading"] = "本地开发工具钩子",
            ["Setup.HookDescription"] = "钩子通过 --emit 直连 AgentCue，比系统通知更及时、更不易遗漏。",
            ["Setup.SystemToast"] = "系统通知总开关",
            ["Setup.SystemToastOff"] = "已被关闭：请在「系统 → 通知」中打开总开关",
            ["Setup.SystemToastOn"] = "已开启",
            ["Setup.SystemToastUnset"] = "未显式设置（默认为开启）",
            ["Setup.AppPermission"] = "{0} 通知权限",
            ["Setup.AppMuted"] = "已被系统静音：请在通知设置中允许 {0}",
            ["Setup.AppAllowed"] = "允许",
            ["Setup.BrowserAiSites"] = "{0} AI 站点",
            ["Setup.BrowserNoPrefsInstalled"] = "尚未读取到配置文件，打开一次该浏览器后再自检",
            ["Setup.BrowserNotInstalled"] = "未安装",
            ["Setup.BrowserAuthorized"] = "已授权：{0}",
            ["Setup.BrowserNoneAuthorized"] = "尚未授权任何 AI 站点",
            ["Setup.BrowserMissingHint"] = "在 {0} 地址栏左侧将通知设为「允许」",
            ["Setup.HookItem"] = "{0} 钩子",
            ["Setup.HookEnabled"] = "已挂载（--emit 通道）",
            ["Setup.HookDisabled"] = "未挂载：安装该工具后重启 AgentCue 会自动接入"
        };

    /// <summary>en-US 字典。键集合与 <see cref="ZhCnCatalog"/> 完全对称。</summary>
    private static readonly IReadOnlyDictionary<string, string> EnUsCatalog =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ---- Island ----
            ["Island.Header"] = "Pending tasks ({0})",
            ["Island.ClearAll"] = "Clear all",
            ["Island.Dismiss"] = "Dismiss",
            ["Island.CardDefaultSubtitle"] = "Task completed",
            ["Island.CardActionRequiredSubtitle"] = "Waiting for your input",
            ["Island.IdleHint"] = "No pending tasks · listening",
            ["Island.PillHint"] = "Click to expand the task list",
            ["Island.TargetClosed"] = "The target window has been closed",

            // ---- Task state ----
            ["State.Running"] = "Running",
            ["State.Completed"] = "Done",
            ["State.Failed"] = "Failed",
            ["State.ActionRequired"] = "Action Required",

            // ---- Tray ----
            ["Tray.Tooltip"] = "AgentCue",
            ["Tray.ToggleIsland"] = "Show / Hide Island",
            ["Tray.EnvironmentCheck"] = "Environment & permissions check",
            ["Tray.ClearAll"] = "Clear all tasks",
            ["Tray.AutoStart"] = "Start with Windows",
            ["Tray.SendTest"] = "Send test notification",
            ["Tray.OpenConfig"] = "Open config folder",
            ["Tray.OpenDiagnostics"] = "View diagnostics log",
            ["Tray.Exit"] = "Exit AgentCue",
            ["Tray.Language"] = "Language",
            ["Tray.LanguageAuto"] = "Match Windows",
            ["Tray.LanguageChinese"] = "简体中文",
            ["Tray.LanguageEnglish"] = "English",

            // ---- Balloons ----
            ["Balloon.AgentCue"] = "AgentCue",
            ["Balloon.AutoStartOn"] = "Start with Windows enabled",
            ["Balloon.AutoStartOff"] = "Start with Windows disabled",
            ["Balloon.AutoStartFailed"] = "Unable to change the auto start setting",
            ["Balloon.TestSent"] = "Test notification sent",
            ["Balloon.OpenLogFailed"] = "Unable to open the diagnostics log",
            ["Balloon.StartupGuidance"] = "Some notification channels are not enabled. Click to see how to connect.",
            ["Balloon.LanguageSwitched"] = "Language switched to {0}",

            // ---- Hooks ----
            ["Hook.PermissionTitle"] = "OpenCode is waiting for confirmation",

            // ---- Setup guide ----
            ["Setup.Title"] = "AgentCue · Environment & Permissions",
            ["Setup.HeadlineNeedsGuidance"] = "A few notification channels are still disabled",
            ["Setup.HeadlineReady"] = "All notification channels are ready",
            ["Setup.SubheadlineNeedsGuidance"] = "Once the items below are enabled, completion alerts from Cursor, WorkBuddy and web AI tools will gather into the island automatically.",
            ["Setup.SubheadlineReady"] = "Nothing to do. AgentCue is listening to every enabled channel in the background.",
            ["Setup.CheckedAt"] = "Checked at {0}",
            ["Setup.Recheck"] = "Recheck",
            ["Setup.OpenWindowsSettings"] = "Open Windows notification settings",
            ["Setup.Footer"] = "This page only reads system and browser configuration locally and never changes any setting.",
            ["Setup.StatusReady"] = "Ready",
            ["Setup.StatusPending"] = "Pending",
            ["Setup.SystemHeading"] = "Windows notifications",
            ["Setup.SystemDescription"] = "Windows notifications and per-app notifications must be allowed so AgentCue can receive toasts.",
            ["Setup.BrowserHeading"] = "Browser web AI sites",
            ["Setup.BrowserDescription"] = "Allow notifications from the address bar of each AI site. No extension is required.",
            ["Setup.HookHeading"] = "Local developer-tool hooks",
            ["Setup.HookDescription"] = "Hooks call AgentCue through --emit, which is faster and more reliable than system toasts.",
            ["Setup.SystemToast"] = "Windows notifications",
            ["Setup.SystemToastOff"] = "Disabled: turn it on in Settings → System → Notifications",
            ["Setup.SystemToastOn"] = "Enabled",
            ["Setup.SystemToastUnset"] = "Not explicitly set (enabled by default)",
            ["Setup.AppPermission"] = "{0} notification permission",
            ["Setup.AppMuted"] = "Muted by Windows: allow {0} in notification settings",
            ["Setup.AppAllowed"] = "Allowed",
            ["Setup.BrowserAiSites"] = "{0} AI sites",
            ["Setup.BrowserNoPrefsInstalled"] = "Preferences not found yet. Open this browser once and recheck.",
            ["Setup.BrowserNotInstalled"] = "Not installed",
            ["Setup.BrowserAuthorized"] = "Allowed: {0}",
            ["Setup.BrowserNoneAuthorized"] = "No AI site allowed yet",
            ["Setup.BrowserMissingHint"] = "Set notifications to Allowed for {0} from the address bar",
            ["Setup.HookItem"] = "{0} hook",
            ["Setup.HookEnabled"] = "Mounted (--emit channel)",
            ["Setup.HookDisabled"] = "Not mounted: install the tool and restart AgentCue to mount it automatically"
        };

    private readonly Func<string> _regionHint;
    private readonly Action<string>? _persist;
    private string _configured;
    private string _resolved;
    private string _revision = "0";

    /// <summary>
    /// 构造本地化服务。
    /// </summary>
    /// <param name="configuredLanguage">配置值（<c>auto</c>/<c>zh-CN</c>/<c>en-US</c>）。</param>
    /// <param name="persist">切换语言时的落盘回调。</param>
    /// <param name="regionHint">
    /// 区域线索来源（时区 Id / 区域码 / 语言标签）。默认按"时区优先"探测本机。
    /// 测试通过注入它来隔离真实系统区域。
    /// </param>
    public LocalizationService(
        string? configuredLanguage = null,
        Action<string>? persist = null,
        Func<string>? regionHint = null)
    {
        _persist = persist;
        // 未注入时按"时区优先"探测用户区域（含中文时区/区域码/语言标签）。
        _regionHint = regionHint ?? DetectRegionHint;
        _configured = Normalize(configuredLanguage);
        _resolved = Resolve(_configured, _regionHint);
    }

    /// <summary>全局单例。主进程内所有界面共用一份，保证切换后所有窗口同步刷新。</summary>
    public static LocalizationService Current => Shared.Value;

    /// <summary>语言切换后触发。订阅者应立即用新语言重建界面文案。</summary>
    public event Action? LanguageChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>配置值：<c>auto</c> / <c>zh-CN</c> / <c>en-US</c>。</summary>
    public string ConfiguredLanguage => _configured;

    /// <summary>实际生效的语言：<c>zh-CN</c> 或 <c>en-US</c>。</summary>
    public string ResolvedLanguage => _resolved;

    public bool IsChinese => _resolved == ChineseSimplified;

    /// <summary>每次切换递增，可用于强制重建绑定。</summary>
    public string Revision => _revision;

    /// <summary>返回某个语言字典的键集合（用于校验中英字典对称）。</summary>
    public static IReadOnlyCollection<string> KeysFor(string language)
    {
        return (IsChineseTag(language) ? ZhCnCatalog.Keys : EnUsCatalog.Keys).ToArray();
    }

    /// <summary>全部键（两套字典并集），用于完整性校验。</summary>
    public static IReadOnlyCollection<string> AllKeys =>
        ZhCnCatalog.Keys.Union(EnUsCatalog.Keys, StringComparer.Ordinal).ToArray();

    /// <summary>取当前语言的文案；缺失时回退到另一语言，再回退到键名本身。</summary>
    public string Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var primary = IsChinese ? ZhCnCatalog : EnUsCatalog;
        if (primary.TryGetValue(key, out var text))
        {
            return text;
        }

        var fallback = IsChinese ? EnUsCatalog : ZhCnCatalog;
        return fallback.TryGetValue(key, out var other) ? other : key;
    }

    /// <summary>取文案并填充占位符。</summary>
    public string Format(string key, params object?[] args)
    {
        var template = Get(key);
        if (args is null || args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// 切换语言。取值为 <c>auto</c> / <c>zh-CN</c> / <c>en-US</c>，其余值按 <c>auto</c> 处理。
    /// 立即落盘并触发 <see cref="LanguageChanged"/>。
    /// </summary>
    public void SetLanguage(string? language)
    {
        var normalized = Normalize(language);
        var resolved = Resolve(normalized, _regionHint);
        var configuredChanged = !string.Equals(normalized, _configured, StringComparison.Ordinal);
        var resolvedChanged = !string.Equals(resolved, _resolved, StringComparison.Ordinal);

        _configured = normalized;
        _resolved = resolved;

        // 只有用户选择真的变了才落盘；重复设定同一值不应反复写文件。
        if (configuredChanged)
        {
            _persist?.Invoke(normalized);
        }

        if (!configuredChanged && !resolvedChanged)
        {
            return;
        }

        _revision = (int.TryParse(_revision, out var value) ? value + 1 : 1)
            .ToString(CultureInfo.InvariantCulture);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResolvedLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Revision)));
        LanguageChanged?.Invoke();
    }

    /// <summary>把任意输入归一化为三个有效值之一。</summary>
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return Auto;
        }

        var value = language.Trim();
        if (value.Equals(Auto, StringComparison.OrdinalIgnoreCase))
        {
            return Auto;
        }

        if (IsChineseTag(value))
        {
            return ChineseSimplified;
        }

        if (value.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return English;
        }

        return Auto;
    }

    /// <summary>按配置值与系统区域（时区）解析出实际语言。</summary>
    public static string Resolve(string? configuredLanguage, Func<string>? regionHint = null)
    {
        var normalized = Normalize(configuredLanguage);
        if (normalized == ChineseSimplified || normalized == English)
        {
            return normalized;
        }

        // 用户显式选了 zh-CN / en-US 时直接返回，只有 auto 才做探测。
        var hint = (regionHint ?? DetectRegionHint)();
        return IsChineseRegion(hint) ? ChineseSimplified : English;
    }

    /// <summary>
    /// 探测用户所在区域，返回用于判定的字符串（形如 <c>China Standard Time</c> 或 <c>zh-CN</c>）。
    /// <para>
    /// 以**时区**为首要依据（用户明确要求"按用户设置的时区选择语言"），
    /// 时区不可用时才依次回落到区域设置与 UI 语言，避免非交互 session 下抛异常。
    /// </para>
    /// </summary>
    public static string DetectRegionHint()
    {
        // 1) 时区 Id：中文 Windows 为 "China Standard Time"，
        //    IANA 风格（WSL/容器/部分环境）为 "Asia/Shanghai"。
        try
        {
            var zone = TimeZoneInfo.Local;
            if (!string.IsNullOrWhiteSpace(zone.Id))
            {
                return zone.Id;
            }
        }
        catch (Exception)
        {
            // 继续回落。
        }

        // 2) 区域/地理信息：优先两字母国家码，其次三位数字码。
        try
        {
            var region = RegionInfo.CurrentRegion;
            if (!string.IsNullOrWhiteSpace(region.TwoLetterISORegionName))
            {
                return region.TwoLetterISORegionName;
            }
        }
        catch (Exception)
        {
        }

        // 3) 最后的兜底：UI 语言。
        try
        {
            return CultureInfo.CurrentUICulture.Name ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 判定某个区域线索是否属于中文环境。
    /// 覆盖：中文时区（China Standard Time / Asia/Shanghai 等）、
    /// 中文区域码（CN / CHN）、中文语言标签（zh-*）。
    /// </summary>
    public static bool IsChineseRegion(string? regionHint)
    {
        if (string.IsNullOrWhiteSpace(regionHint))
        {
            return false;
        }

        var value = regionHint.Trim();
        return ChineseTimeZoneIds.Contains(value)
            || ChineseRegionCodes.Contains(value)
            || IsChineseTag(value);
    }

    /// <summary>中文时区 Id（Windows 与时区数据库两种命名）。</summary>
    private static readonly HashSet<string> ChineseTimeZoneIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "China Standard Time",
        "Asia/Shanghai",
        "Asia/Chongqing",
        "Asia/Chungking",
        "Asia/Harbin",
        "Asia/Urumqi",
        "Asia/Kashgar",
        "Asia/Hong_Kong",
        "Hong Kong Standard Time",
        "Asia/Macau",
        "Macao Standard Time",
        "Asia/Taipei",
        "Taipei Standard Time"
    };

    /// <summary>中文区域码：ISO 3166 两字母与三位数字形式。</summary>
    private static readonly HashSet<string> ChineseRegionCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "CN",
        "CHN",
        "HK",
        "HKG",
        "MO",
        "MAC",
        "TW",
        "TWN",
        "156",  // 中国
        "344",  // 香港
        "446",  // 澳门
        "158"   // 台湾
    };

    /// <summary>构造默认实例：从 <see cref="AppPaths.Current"/> 的配置读取并落盘。</summary>
    public static LocalizationService CreateDefault()
    {
        var raw = ReadConfiguredLanguage();
        var service = new LocalizationService(raw, PersistLanguage);

        // 配置里是空值/无效值（如手工改成 "klingon"）时，把归一化后的结果写回，
        // 让 rules.json 始终只含三个有效值之一。
        if (!string.Equals(raw, service.ConfiguredLanguage, StringComparison.Ordinal))
        {
            PersistLanguage(service.ConfiguredLanguage);
        }

        return service;
    }

    /// <summary>语言切换后的显示名（用于气泡提示）。</summary>
    public string DisplayName(string language)
    {
        return Normalize(language) switch
        {
            ChineseSimplified => Get("Tray.LanguageChinese"),
            English => Get("Tray.LanguageEnglish"),
            _ => Get("Tray.LanguageAuto")
        };
    }

    private static bool IsChineseTag(string? language)
    {
        return !string.IsNullOrWhiteSpace(language)
            && language.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadConfiguredLanguage()
    {
        try
        {
            var path = AppPaths.Current.RulesFilePath;
            if (!File.Exists(path))
            {
                return DefaultLanguage;
            }

            // 原样返回文件里的值（可能是无效值），由 CreateDefault 负责归一化并回写。
            return new ConfigLoader().LoadOrCreate(path).Language ?? string.Empty;
        }
        catch (Exception)
        {
            return DefaultLanguage;
        }
    }

    private static void PersistLanguage(string language)
    {
        try
        {
            var path = AppPaths.Current.RulesFilePath;

            // 主进程启动时会创建配置；此处只在配置已存在时写回，避免与启动流程竞争。
            if (!File.Exists(path))
            {
                return;
            }

            var loader = new ConfigLoader();
            var rules = loader.LoadOrCreate(path);
            var normalized = Normalize(language);
            if (string.Equals(rules.Language, normalized, StringComparison.Ordinal))
            {
                return;
            }

            rules.Language = normalized;
            loader.Save(path, rules);
        }
        catch (Exception)
        {
            // 落盘失败不影响本次会话内的语言切换。
        }
    }
}
