using System.Globalization;
using System.Xml.Linq;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 归一化后的通知任务，供采集器直接转换为 <c>AgentTaskEvent</c>。
/// <para>
/// <see cref="Kind"/> 是按文本语义推断出的事件类别：命中"等待确认 / 审批 / 请处理"
/// 一类关键字时为 <c>action-required</c>，其余为 <c>completed</c>。
/// </para>
/// </summary>
public sealed record ParsedToast(
    string SourceId,
    string Title,
    string Subtitle,
    string RouteType,
    Dictionary<string, string> RoutePayload,
    string Kind = AgentTaskKind.Completed,
    string? LaunchUri = null,
    string? TabTitle = null,
    string? TabDomain = null);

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

    /// <summary>
    /// 允许直达的协议白名单。<b>只有这里列出的前缀才会被写入 <c>launchUri</c></b>，
    /// 其余（<c>file://</c> / <c>http://</c> / <c>javascript:</c> 等）一律丢弃，
    /// 避免通知载荷把任意命令或本地文件带进 <c>UseShellExecute</c>。
    /// </summary>
    private static readonly string[] AllowedLaunchSchemePrefixes = ["workbuddy://"];

    /// <summary>launch 值的最大可接受长度，防御异常超长载荷。</summary>
    public const int MaxLaunchUriLength = 2048;

    /// <summary>RoutePayload 中承载协议直达链接的键名（与路由层约定一致）。</summary>
    public const string LaunchUriKey = "launchUri";

    /// <summary>RoutePayload 中承载目标标签页标题的键名。</summary>
    public const string TabTitleKey = "tabTitle";

    /// <summary>RoutePayload 中承载目标标签页域名（不含 scheme）的键名。</summary>
    public const string TabDomainKey = "tabDomain";

    /// <summary>
    /// 等待用户交互 / 审批的语义关键字（不区分大小写）。
    /// <para>
    /// 桌面通知的文本由各客户端自行撰写，没有统一协议，只能按措辞识别。
    /// 命中的典型例子：WorkBuddy 的"任务等待确认，请处理"、Cursor 的
    /// "Approval needed"、Claude 的 "permission required"。
    /// </para>
    /// <para>
    /// 孤立的 "ok" 仍然排除。"allow" / "consent" 按整词匹配，因此
    /// "Updated allowlist"、"Allowed 3 hosts" 不会被当成催办。
    /// </para>
    /// </summary>
    private static readonly string[] ActionRequiredMarkers =
    [
        "等待确认",
        "等待批准",
        "等待审批",
        "请处理",
        "请确认",
        "请批准",
        "请选择",
        "需要确认",
        "需要批准",
        "需要你",
        "待确认",
        "待审批",
        "等待决定",
        "授权",
        "批准",
        "确认",
        // ---- 中文审批/输入请求的常见措辞（缺一条就会漏拦截，被当成完成吞掉）----
        "需要输入",
        "需要你输入",
        "需要更多信息",
        "等待输入",
        "等待你的输入",
        "需要你的选择",
        "等待你的选择",
        "请求权限",
        "请求访问",
        "允许执行",
        "允许运行",
        "授权访问",
        "waiting for",
        "awaiting",
        "approval",
        "approve",
        "permission",
        "confirm",
        "action required",
        "needs your",
        "needs input",
        "requires input",
        // ---- 高置信度多词审批短语（不引入孤立 allow/ok） ----
        "allow command",
        "allow execution",
        "grant access",
        "needs your input",
        "run command?",
        "approve command"
    ];

    private static readonly string[] BrowserMarkers = ["chrome", "msedge", "edge", "firefox", "brave", "vivaldi", "opera", "arc"];

    private static readonly Dictionary<string, string> ClientHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["workbuddy"] = "WorkBuddy",
        ["antigravity"] = "Antigravity",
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

    /// <summary>
    /// 始终参与匹配的客户端标记。即使用户的 <c>rules.json</c> 还是旧词表，
    /// 应用标识里出现这些名字也要收进来。
    /// </summary>
    private static readonly string[] BuiltInClientKeywords = ["antigravity"];

    private readonly List<string> _keywords;

    /// <summary>把内置客户端标记并进调用方词表，已有项不重复添加。</summary>
    public static IReadOnlyList<string> MergeKnownClients(IEnumerable<string>? keywords)
    {
        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (keywords is not null)
        {
            foreach (var keyword in keywords)
            {
                if (string.IsNullOrWhiteSpace(keyword))
                {
                    continue;
                }

                var trimmed = keyword.Trim();
                if (seen.Add(trimmed))
                {
                    merged.Add(trimmed);
                }
            }
        }

        foreach (var builtIn in BuiltInClientKeywords)
        {
            if (seen.Add(builtIn))
            {
                merged.Add(builtIn);
            }
        }

        return merged;
    }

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

        // 桌面客户端的 AppId 先于标题/正文里的网页关键词。
        // electron.app.Antigravity 的正文提到 Gemini 时，仍然归属 antigravity。
        var desktop = MatchDesktopSource(application);
        var browser = desktop is null ? FindBrowser(application) : null;
        var isBrowser = browser is not null;
        var keyword = desktop ?? FindKeyword(haystack) ?? FindKeyword(application);
        if (keyword is null)
        {
            return new ToastParseResult(ToastMatchKind.Unrelated, null, "no-keyword");
        }

        var sourceId = desktop ?? (isBrowser ? "web" : ResolveSourceId(keyword));
        var hint = isBrowser
            ? browser!
            : desktop ?? ResolveHint(application, keyword);

        // 协议直达只对受信任协议放行；白名单外的 launch 一律视为"没有链接"。
        var rawLaunch = ExtractLaunch(payloadXml);
        var launchUri = FilterLaunchUri(rawLaunch);

        // 标签页线索：优先取 attribution 里的站点域名，其次从 Chrome 的 pipe 分隔 launch 里挖主机名。
        var attribution = ExtractAttributionDomain(payloadXml);
        var tabDomain = attribution ?? (isBrowser ? ExtractDomainFromLaunch(rawLaunch) : null);
        var tabTitle = isBrowser ? title : null;

        var payload = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appHint"] = hint,
            ["titleHint"] = title
        };
        if (application.Length > 0)
        {
            payload["appId"] = application;
        }

        if (launchUri is not null)
        {
            payload[LaunchUriKey] = launchUri;
        }

        if (!string.IsNullOrWhiteSpace(tabTitle))
        {
            payload[TabTitleKey] = tabTitle!;
        }

        if (!string.IsNullOrWhiteSpace(tabDomain))
        {
            payload[TabDomainKey] = tabDomain!;
        }

        var subtitle = isBrowser
            ? (keyword.Length > 0 ? keyword : hint)
            : application;
        return new ToastParseResult(
            ToastMatchKind.Accepted,
            new ParsedToast(
                sourceId,
                title,
                subtitle,
                AppWindowRoute,
                payload,
                ClassifyKind(title, body, isBrowser),
                launchUri,
                tabTitle,
                tabDomain),
            keyword);
    }

    /// <summary>
    /// 读取 <c>&lt;toast launch="..."&gt;</c>。Windows 可能把 launch 放在根节点或
    /// 第一个 toast 元素上，两处都尝试。解析失败返回 <c>null</c>，绝不抛异常。
    /// </summary>
    public static string? ExtractLaunch(string? payloadXml)
    {
        if (string.IsNullOrWhiteSpace(payloadXml))
        {
            return null;
        }

        try
        {
            var document = XDocument.Parse(payloadXml, LoadOptions.None);
            var toast = document.Descendants()
                .FirstOrDefault(element => element.Name.LocalName.Equals("toast", StringComparison.OrdinalIgnoreCase));
            var value = toast?.Attribute("launch")?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 白名单校验：只放行 <see cref="AllowedLaunchSchemePrefixes"/> 中的协议。
    /// <para>
    /// 额外拒绝控制字符（含 NUL / 换行，防止命令注入式载荷）、超长值、
    /// 畸形多斜杠（<c>workbuddy:////evil</c>）以及空主机名；不做任何"看起来像 URI"
    /// 的宽松猜测——宁可回退窗口置顶，也不启动未知协议。
    /// </para>
    /// </summary>
    public static string? FilterLaunchUri(string? launch)
    {
        if (string.IsNullOrWhiteSpace(launch))
        {
            return null;
        }

        var value = launch.Trim();
        if (value.Length == 0 || value.Length > MaxLaunchUriLength)
        {
            return null;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return null;
            }
        }

        // 畸形多斜杠（scheme 后接 3 个及以上 '/'）会被 Uri 宽松解析成合法 host，
        // 属于典型的绕过构造手法，直接拒绝。
        if (HasMalformedSlashes(value))
        {
            return null;
        }

        var matchedScheme = false;
        foreach (var prefix in AllowedLaunchSchemePrefixes)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                matchedScheme = true;
                break;
            }
        }

        if (!matchedScheme)
        {
            return null;
        }

        // 结构必须合法，且必须有非空 host（workbuddy:///x 这类无 host 形态一律拒绝）。
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            return null;
        }

        return value;
    }

    /// <summary>检测 <c>scheme:////</c> 这类畸形多斜杠（scheme 之后出现 3 个及以上连续 '/'）。</summary>
    public static bool HasMalformedSlashes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        // 从 "://" 之后的第一个 '/' 开始数（schemeEnd 指向 ':'，故 +1）。
        var slashes = 0;
        for (var i = schemeEnd + 1; i < value.Length && value[i] == '/'; i++)
        {
            slashes++;
        }

        return slashes > 2;
    }

    /// <summary>
    /// 从 <c>&lt;text placement="attribution"&gt;gemini.google.com&lt;/text&gt;</c> 取站点域名。
    /// 也兼容带 scheme 的写法。取值失败返回 <c>null</c>。
    /// </summary>
    public static string? ExtractAttributionDomain(string? payloadXml)
    {
        if (string.IsNullOrWhiteSpace(payloadXml))
        {
            return null;
        }

        try
        {
            var document = XDocument.Parse(payloadXml, LoadOptions.None);
            foreach (var element in document.Descendants())
            {
                if (!element.Name.LocalName.Equals("text", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var placement = element.Attribute("placement")?.Value;
                if (!string.Equals(placement?.Trim(), "attribution", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var domain = NormalizeDomain(element.Value);
                if (domain is not null)
                {
                    return domain;
                }
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Chrome 的 launch 形如 <c>0|1|Default|Chrome|0|https://gemini.google.com/|...</c>，
    /// 逐段找第一个 http(s) 地址并取主机名。找不到返回 <c>null</c>。
    /// </summary>
    public static string? ExtractDomainFromLaunch(string? launch)
    {
        if (string.IsNullOrWhiteSpace(launch))
        {
            return null;
        }

        foreach (var token in launch.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = token.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var domain = NormalizeDomain(value);
                if (domain is not null)
                {
                    return domain;
                }
            }
        }

        return null;
    }

    /// <summary>把域名/URL 归一化成小写主机名（去掉 scheme、端口、路径与 <c>www.</c>）。</summary>
    public static string? NormalizeDomain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                return null;
            }

            text = uri.Host;
        }
        else
        {
            // 裸域名：切掉路径、端口。
            var slash = text.IndexOf('/');
            if (slash >= 0)
            {
                text = text[..slash];
            }

            var colon = text.IndexOf(':');
            if (colon >= 0)
            {
                text = text[..colon];
            }
        }

        text = text.Trim().TrimEnd('.').ToLowerInvariant();
        if (text.Length == 0 || text.Contains(' '))
        {
            return null;
        }

        // 只接受形如 a.b 的主机名，避免把任意单词当域名。
        if (!text.Contains('.', StringComparison.Ordinal))
        {
            return null;
        }

        return text;
    }

    /// <summary>
    /// 按标题 + 正文的措辞推断语义类别。
    /// 只覆盖"等待用户操作"这一类：命中任一关键字即 <c>action-required</c>，否则 <c>completed</c>。
    /// 浏览器聊天回复里的「确认 / 等待确认 / 授权 / allow / confirm」不单独触发审批。
    /// </summary>
    public static string ClassifyKind(string? title, string? body, bool browserConversation = false)
    {
        return HasActionRequiredSemantics(title, browserConversation) || HasActionRequiredSemantics(body, browserConversation)
            ? AgentTaskKind.ActionRequired
            : AgentTaskKind.Completed;
    }

    /// <summary>某段文本是否带有"等你操作"的语义。</summary>
    public static bool HasActionRequiredSemantics(string? text, bool browserConversation = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var marker in ActionRequiredMarkers)
        {
            if (browserConversation && IsBrowserCasualMarker(marker))
            {
                continue;
            }

            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (browserConversation)
        {
            return false;
        }

        // 整词，避免 allowlist / Allowed 把完成通知误判成审批。
        return ContainsWholeWord(text, "allow") || ContainsWholeWord(text, "consent");
    }

    /// <summary>聊天回复里的日常用词。浏览器通知不靠它们升成等待确认。</summary>
    private static bool IsBrowserCasualMarker(string marker)
    {
        if (marker.Contains("确认", StringComparison.Ordinal) || marker.Contains("授权", StringComparison.Ordinal))
        {
            return true;
        }

        return marker.Equals("confirm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 只看应用标识，不看标题和正文。
    /// 命中 Antigravity / Cursor / Claude / Codex 时，来源锁定为对应桌面客户端。
    /// </summary>
    private static string? MatchDesktopSource(string application)
    {
        if (string.IsNullOrWhiteSpace(application) || FindBrowser(application) is not null)
        {
            return null;
        }

        (string Marker, string Source)[] clients =
        [
            ("antigravity", "antigravity"),
            ("anysphere.cursor", "cursor"),
            ("cursor", "cursor"),
            ("codex", "codex"),
            ("claude", "claude")
        ];
        foreach (var (marker, source) in clients)
        {
            if (application.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return source;
            }
        }

        return null;
    }

    private static bool ContainsWholeWord(string text, string word)
    {
        var index = 0;
        while (index < text.Length)
        {
            var found = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var beforeOk = found == 0 || !char.IsLetterOrDigit(text[found - 1]);
            var after = found + word.Length;
            var afterOk = after >= text.Length || !char.IsLetterOrDigit(text[after]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            index = found + word.Length;
        }

        return false;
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

        foreach (var keyword in BuiltInClientKeywords)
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

    /// <summary>
    /// 把桌面客户端最靠前的主窗口写进路由载荷。
    /// 工程名来自窗口标题；已有更具体的对话标题时不覆盖。
    /// </summary>
    public static void ApplyDesktopHostAnchor(
        IDictionary<string, string> payload,
        string sourceId,
        DesktopHostWindow? host)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (host is not { } window || window.Hwnd <= 0 || !IsDesktopClient(sourceId))
        {
            return;
        }

        payload[AgentTaskEvent.HostHwndKey] = window.Hwnd.ToString(CultureInfo.InvariantCulture);
        var project = StripEditorSuffix(window.Title);
        if (project is null)
        {
            return;
        }

        if (!payload.TryGetValue("workspacePath", out var workspace) || string.IsNullOrWhiteSpace(workspace))
        {
            payload["workspacePath"] = project;
        }

        if (!payload.TryGetValue(AgentTaskEvent.ConversationTitleKey, out var title)
            || string.IsNullOrWhiteSpace(title)
            || IsGenericLabel(title))
        {
            payload[AgentTaskEvent.ConversationTitleKey] = project;
        }
    }

    public static bool IsDesktopClient(string? sourceId)
    {
        return sourceId?.Trim().ToLowerInvariant() is "antigravity" or "cursor" or "claude" or "codex";
    }

    /// <summary>剥掉编辑器标题后缀。空标题、纯应用名和通用状态词不算工程名。</summary>
    public static string? StripEditorSuffix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        string[] suffixes = [" - Cursor", " - Antigravity", " - Visual Studio Code", " - Codex", " - Claude"];
        foreach (var suffix in suffixes)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && text.Length > suffix.Length)
            {
                text = text[..^suffix.Length].Trim();
                break;
            }
        }

        return text.Length == 0 || IsGenericLabel(text) ? null : text;
    }

    private static bool IsGenericLabel(string text)
    {
        var value = text.Trim();
        return value.Equals("任务执行中", StringComparison.Ordinal)
            || value.Equals("任务已完成", StringComparison.Ordinal)
            || value.Equals("Task Running", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Task completed", StringComparison.OrdinalIgnoreCase)
            || value.Equals("等待确认", StringComparison.Ordinal)
            || value.Equals("等待决定", StringComparison.Ordinal)
            || value.Equals("需要确认", StringComparison.Ordinal)
            || value.Equals("Action Required", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Antigravity", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Cursor", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Visual Studio Code", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Codex", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Claude", StringComparison.OrdinalIgnoreCase);
    }
}
