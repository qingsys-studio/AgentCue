using System.Globalization;
using System.Xml.Linq;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 归一化后的通知任务，供采集器直接转换为 <c>AgentTaskEvent</c>。
/// </summary>
public sealed record ParsedToast(
    string SourceId,
    string Title,
    string Subtitle,
    string RouteType,
    Dictionary<string, string> RoutePayload);

public enum ToastMatchKind
{
    Accepted,
    SelfNotification,
    Unrelated,
    Malformed
}

public readonly record struct ToastParseResult(ToastMatchKind Kind, ParsedToast? Toast, string Reason);

/// <summary>
/// 纯逻辑 Toast 解析器：抽取 &lt;text&gt; 节点，按来源应用标识与关键字白名单判定，
/// 并把命中项归一化成 <c>app-window</c> 路由载荷。不读取任何系统状态。
/// </summary>
public sealed class ToastPayloadParser
{
    public const string AppWindowRoute = "app-window";
    public const string SelfMarker = "agentcue";

    /// <summary>Windows 为托盘图标自动生成的 AUMID 前缀，形如 <c>NotifyIconGeneratedAumid_123456</c>。</summary>
    public const string NotifyIconAumidPrefix = "NotifyIconGeneratedAumid_";

    private static readonly string[] BrowserMarkers = ["chrome", "msedge", "edge", "firefox", "brave", "vivaldi", "opera"];

    private static readonly Dictionary<string, string> ClientHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["workbuddy"] = "WorkBuddy",
        ["deepseek"] = "DeepSeek",
        ["cursor"] = "Cursor",
        ["codex"] = "Codex",
        ["claude"] = "Claude",
        ["kimi"] = "Kimi",
        ["qwen"] = "Qwen",
        ["doubao"] = "Doubao",
        ["perplexity"] = "Perplexity",
        ["poe"] = "Poe",
        ["chatgpt"] = "ChatGPT",
        ["openai"] = "OpenAI",
        ["gemini"] = "Gemini"
    };

    /// <summary>
    /// 应用标识（<c>NotificationHandler.PrimaryId</c>）到通用 <c>appHint</c> 的映射表。
    /// 顺序敏感：更具体的标记必须排在更宽泛的标记之前（如 <c>msedge</c> 在 <c>edge</c> 之前）。
    /// 目标值一律是小写短名，与窗口激活器的别名表、进程名子串匹配保持一致。
    /// </summary>
    private static readonly (string Marker, string Hint)[] AppHintMarkers =
    [
        ("msedge", "msedge"),
        ("microsoftedge", "msedge"),
        ("microsoft.microsoftedge", "msedge"),
        ("workbuddy", "workbuddy"),
        ("deepseek", "deepseek"),
        ("antigravity", "antigravity"),
        ("chrome", "chrome"),
        ("firefox", "firefox"),
        ("brave", "brave"),
        ("vivaldi", "vivaldi"),
        ("opera", "opera"),
        ("cursor", "cursor"),
        ("codex", "codex"),
        ("claude", "claude"),
        ("kimi", "kimi"),
        ("qwen", "qwen"),
        ("doubao", "doubao"),
        ("perplexity", "perplexity"),
        ("poe", "poe"),
        ("chatgpt", "chatgpt"),
        ("openai", "openai"),
        ("gemini", "gemini")
    ];

    private readonly List<string> _keywords;

    public ToastPayloadParser(IEnumerable<string>? keywords = null)
    {
        _keywords = (keywords ?? [])
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => keyword.Trim())
            .ToList();
    }

    public ToastParseResult Parse(RawToastNotification raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return Parse(raw.AppId, raw.PayloadXml);
    }

    /// <summary>
    /// 把一条原始 Toast 归一化。<paramref name="appId"/> 传入 <c>NotificationHandler.PrimaryId</c>。
    /// </summary>
    public ToastParseResult Parse(string? appId, string? payloadXml)
    {
        var application = (appId ?? string.Empty).Trim();
        if (application.Contains(SelfMarker, StringComparison.OrdinalIgnoreCase))
        {
            return new ToastParseResult(ToastMatchKind.SelfNotification, null, "self");
        }

        var texts = ExtractTexts(payloadXml);
        if (texts.Count == 0)
        {
            return new ToastParseResult(ToastMatchKind.Malformed, null, "no-text");
        }

        var title = texts[0];
        var body = texts.Count > 1 ? string.Join(" ", texts.Skip(1)) : string.Empty;
        var haystack = application + " " + title + " " + body;
        var keyword = FindKeyword(haystack) ?? FindKeyword(application);
        if (keyword is null)
        {
            return new ToastParseResult(ToastMatchKind.Unrelated, null, "no-keyword");
        }

        var browser = FindBrowser(application);
        var isBrowser = browser is not null;
        var sourceId = isBrowser ? "web" : ResolveSourceId(keyword);
        var hint = isBrowser
            ? browser!
            : ResolveHint(application, keyword);
        var payload = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appHint"] = hint,
            ["titleHint"] = title
        };
        if (application.Length > 0)
        {
            payload["appId"] = application;
        }

        var subtitle = isBrowser
            ? (keyword.Length > 0 ? keyword : hint)
            : application;
        return new ToastParseResult(
            ToastMatchKind.Accepted,
            new ParsedToast(sourceId, title, subtitle, AppWindowRoute, payload),
            keyword);
    }

    /// <summary>
    /// 把真实应用标识（<c>PrimaryId</c>）归一化成通用 <c>appHint</c> 短名。
    /// 例如 <c>Chrome</c> → <c>chrome</c>、<c>Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App</c> → <c>msedge</c>、
    /// <c>WorkBuddy.WorkBuddy</c> → <c>workbuddy</c>。
    /// </summary>
    public static string NormalizeAppHint(string? applicationId)
    {
        var application = (applicationId ?? string.Empty).Trim();
        if (application.Length == 0)
        {
            return "app";
        }

        var browser = FindBrowser(application);
        if (browser is not null)
        {
            return browser;
        }

        foreach (var (marker, hint) in AppHintMarkers)
        {
            if (application.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return hint;
            }
        }

        return Sanitize(application);
    }

    public static IReadOnlyList<string> ExtractTexts(string? payloadXml)
    {
        if (string.IsNullOrWhiteSpace(payloadXml))
        {
            return [];
        }

        try
        {
            var document = XDocument.Parse(payloadXml, LoadOptions.None);
            var texts = new List<string>();
            foreach (var element in document.Descendants())
            {
                if (!element.Name.LocalName.Equals("text", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = element.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    texts.Add(value);
                }
            }

            return texts;
        }
        catch (Exception)
        {
            // 解析失败只降级为"无文本"，绝不把异常抛给采集循环。
            return [];
        }
    }

    private string? FindKeyword(string haystack)
    {
        if (string.IsNullOrWhiteSpace(haystack))
        {
            return null;
        }

        foreach (var keyword in _keywords)
        {
            if (haystack.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return keyword;
            }
        }

        return null;
    }

    private static string? FindBrowser(string application)
    {
        foreach (var marker in BrowserMarkers)
        {
            if (!application.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return marker switch
            {
                "msedge" => "msedge",
                "edge" => "msedge",
                _ => marker
            };
        }

        return null;
    }

    /// <summary>解析 <c>appHint</c>：优先取应用标识的结构化短名，其次回落到关键字提示。</summary>
    private static string ResolveHint(string application, string keyword)
    {
        var fromApplication = NormalizeAppHint(application);
        if (!fromApplication.Equals("app", StringComparison.Ordinal)
            && !fromApplication.StartsWith("notifyicon", StringComparison.OrdinalIgnoreCase))
        {
            return fromApplication;
        }

        if (ClientHints.TryGetValue(keyword, out var hint))
        {
            return hint.ToLowerInvariant();
        }

        return fromApplication;
    }

    private static string ResolveSourceId(string keyword)
    {
        return ClientHints.TryGetValue(keyword, out var hint)
            ? hint.ToLowerInvariant()
            : "app";
    }

    private static string Sanitize(string application)
    {
        var cleaned = new string(application
            .Where(ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == '_')
            .ToArray());
        return cleaned.Length > 0 ? cleaned : "app";
    }

    public static string ShortTitle(string title, int max)
    {
        if (string.IsNullOrEmpty(title) || title.Length <= max)
        {
            return title;
        }

        return title[..max] + "…";
    }

    public static string InvariantTime(DateTimeOffset timestamp)
    {
        return timestamp.ToString("O", CultureInfo.InvariantCulture);
    }
}
