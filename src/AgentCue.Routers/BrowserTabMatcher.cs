namespace AgentCue.Routers;

/// <summary>
/// 目标标签页的匹配线索：来自通知载荷的 <c>tabTitle</c> / <c>tabDomain</c>。
/// <para>
/// 三者都可以缺失；<see cref="IsEmpty"/> 为 <c>true</c> 时调用方应直接跳过标签页切换，
/// 避免为了"试试看"去启动 UI Automation。
/// </para>
/// </summary>
public readonly record struct BrowserTabHint(string? TabTitle, string? TabDomain, string? AppHint)
{
    private static readonly string[] PayloadKeys = ["tabTitle", "tabDomain", "appHint"];

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(TabTitle)
        && string.IsNullOrWhiteSpace(TabDomain)
        && string.IsNullOrWhiteSpace(AppHint);

    /// <summary>从路由载荷构造线索。任意键缺失都只是空字段，不报错。</summary>
    public static BrowserTabHint FromPayload(IReadOnlyDictionary<string, string>? payload)
    {
        if (payload is null)
        {
            return default;
        }

        return new BrowserTabHint(
            Read(payload, PayloadKeys[0]),
            Read(payload, PayloadKeys[1]),
            Read(payload, PayloadKeys[2]));

        static string? Read(IReadOnlyDictionary<string, string> source, string key)
        {
            return source.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;
        }
    }

    /// <summary>是否指向 Chrome / Edge（只有这两者使用本套 UIA 切换策略）。</summary>
    public bool IsChromiumBrowser()
    {
        return BrowserTabMatcher.IsChromiumAppHint(AppHint);
    }
}

/// <summary>
/// 浏览器标签页切换器抽象。实现方负责 UI Automation 等平台细节，
/// 调用方（<see cref="AppWindowActivator"/>）只关心"有没有切成功"。
/// </summary>
public interface IBrowserTabSwitcher
{
    /// <summary>
    /// 尝试把 <paramref name="browserHwnd"/> 切换到与 <paramref name="hint"/> 最匹配的标签页。
    /// 任何失败（找不到、超时、COM 异常）都必须安静地返回 <c>false</c>。
    /// </summary>
    Task<bool> TrySwitchTabAsync(
        IntPtr browserHwnd,
        BrowserTabHint hint,
        TimeSpan timeout,
        CancellationToken ct);
}

/// <summary>
/// 标签页匹配打分器（纯逻辑，无任何系统依赖，可完整单测）。
/// <para>
/// 打分优先级：标题命中 <c>+40</c> &gt; 域名关键词命中 <c>+30</c> &gt; 品牌别名命中 <c>+20</c>。
/// 得分必须 <c>&gt; 0</c> 才会返回下标，避免把用户切到无关标签页。
/// </para>
/// </summary>
public static class BrowserTabMatcher
{
    /// <summary>标题命中权重。</summary>
    public const int TitleScore = 40;

    /// <summary>域名关键词命中权重。</summary>
    public const int DomainScore = 30;

    /// <summary>品牌别名命中权重。</summary>
    public const int BrandScore = 20;

    /// <summary>无匹配时的返回值。</summary>
    public const int NoMatch = -1;

    /// <summary>
    /// 常见 AI 品牌别名表：键为规范品牌名，值为该品牌在标签页标题里的常见写法。
    /// 全部小写，匹配时统一转小写后做子串判定。
    /// </summary>
    private static readonly Dictionary<string, string[]> BrandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini"] = ["gemini", "google gemini", "bard"],
        ["chatgpt"] = ["chatgpt", "chat gpt", "openai", "gpt-"],
        ["claude"] = ["claude", "anthropic"],
        ["deepseek"] = ["deepseek", "deep seek"],
        ["kimi"] = ["kimi"],
        ["qwen"] = ["qwen", "通义", "tongyi"],
        ["doubao"] = ["doubao", "豆包"],
        ["perplexity"] = ["perplexity"],
        ["poe"] = ["poe"],
        ["copilot"] = ["copilot"],
        ["grok"] = ["grok"]
    };

    /// <summary>域名里不具辨识度的标签（<c>chat.deepseek.com</c> 的 <c>chat</c> 等）。</summary>
    private static readonly HashSet<string> GenericDomainLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "www",
        "www2",
        "chat",
        "app",
        "web",
        "ai",
        "m",
        "search",
        "new",
        "beta"
    };

    /// <summary>
    /// 本套 UIA 切换策略只覆盖 Chromium 系浏览器。
    /// <para>
    /// 除 Chrome / Edge 外，还要覆盖比特浏览器（BitBrowser）及其自定义内核：
    /// 它们同样是 Chromium 内核，UIA 标签页结构一致。
    /// 常见进程名/标识：<c>BitBrowser</c>、<c>bitbrowser</c>、
    /// 以及各环境的自定义内核（<c>chrome</c> 变体、<c>Chromium</c>）。
    /// </para>
    /// </summary>
    public static bool IsChromiumAppHint(string? appHint)
    {
        if (string.IsNullOrWhiteSpace(appHint))
        {
            return false;
        }

        var value = appHint.Trim();
        return value.Contains("chrome", StringComparison.OrdinalIgnoreCase)
            || value.Contains("msedge", StringComparison.OrdinalIgnoreCase)
            || value.Contains("edge", StringComparison.OrdinalIgnoreCase)
            || value.Contains("chromium", StringComparison.OrdinalIgnoreCase)
            || value.Contains("bitbrowser", StringComparison.OrdinalIgnoreCase)
            || value.Contains("bit browser", StringComparison.OrdinalIgnoreCase)
            || value.Contains("brave", StringComparison.OrdinalIgnoreCase)
            || value.Contains("vivaldi", StringComparison.OrdinalIgnoreCase)
            || value.Contains("opera", StringComparison.OrdinalIgnoreCase)
            || value.Contains("比特", StringComparison.Ordinal)
            // 通用标识：扩展在不确定具体浏览器时上报 browser，同样属于浏览器来源。
            || value.Equals("browser", StringComparison.OrdinalIgnoreCase)
            || value.Equals("web", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 在候选标签名里选出最匹配的一个下标；无匹配返回 <see cref="NoMatch"/>。
    /// 同分时取下标最小者（即浏览器里顺序靠前的标签）。
    /// </summary>
    public static int SelectBestIndex(IReadOnlyList<string>? tabNames, BrowserTabHint hint)
    {
        if (tabNames is null || tabNames.Count == 0)
        {
            return NoMatch;
        }

        var title = Normalize(hint.TabTitle);
        var domainKeyword = Normalize(DomainKeyword(hint.TabDomain));
        var brandAliases = BrandAliasesFor(domainKeyword, title, hint.TabTitle);

        var bestIndex = NoMatch;
        var bestScore = 0;
        for (var i = 0; i < tabNames.Count; i++)
        {
            var name = Normalize(tabNames[i]);
            if (name.Length == 0)
            {
                continue;
            }

            var score = Score(name, title, domainKeyword, brandAliases);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestScore > 0 ? bestIndex : NoMatch;
    }

    /// <summary>单个标签名的得分（公开以便单测逐项验证权重）。</summary>
    public static int Score(
        string? tabName,
        string? tabTitle,
        string? domainKeyword,
        IReadOnlyList<string>? brandAliases)
    {
        var name = Normalize(tabName);
        if (name.Length == 0)
        {
            return 0;
        }

        var score = 0;
        var title = Normalize(tabTitle);
        if (title.Length > 0 && name.Contains(title, StringComparison.Ordinal))
        {
            score += TitleScore;
        }

        var keyword = Normalize(domainKeyword);
        if (keyword.Length >= 3 && name.Contains(keyword, StringComparison.Ordinal))
        {
            score += DomainScore;
        }

        if (brandAliases is not null)
        {
            foreach (var alias in brandAliases)
            {
                if (name.Contains(alias, StringComparison.Ordinal))
                {
                    score += BrandScore;
                    break;
                }
            }
        }

        return score;
    }

    /// <summary>
    /// 从域名推导用于匹配的关键词：优先取命中的品牌标签，
    /// 否则取第一个有辨识度的标签（<c>gemini.google.com</c> → <c>gemini</c>）。
    /// </summary>
    public static string? DomainKeyword(string? tabDomain)
    {
        if (string.IsNullOrWhiteSpace(tabDomain))
        {
            return null;
        }

        var labels = tabDomain.Trim()
            .TrimEnd('.')
            .Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0)
        {
            return null;
        }

        foreach (var label in labels)
        {
            if (BrandAliases.ContainsKey(label))
            {
                return label.ToLowerInvariant();
            }
        }

        foreach (var label in labels)
        {
            if (!GenericDomainLabels.Contains(label) && label.Length >= 3)
            {
                return label.ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>
    /// 挑选别名集合：先用域名关键词，再用标题直接命中的品牌键。
    /// 两者都拿不到时返回 <c>null</c>（只有标题/域名两条主规则生效）。
    /// </summary>
    private static IReadOnlyList<string>? BrandAliasesFor(
        string? domainKeyword,
        string? normalizedTitle,
        string? rawTitle)
    {
        if (!string.IsNullOrWhiteSpace(domainKeyword) && BrandAliases.TryGetValue(domainKeyword, out var byDomain))
        {
            return byDomain;
        }

        var title = string.IsNullOrWhiteSpace(normalizedTitle)
            ? Normalize(rawTitle)
            : normalizedTitle;
        if (title.Length == 0)
        {
            return null;
        }

        string? bestKey = null;
        foreach (var key in BrandAliases.Keys)
        {
            if (title.Contains(key, StringComparison.Ordinal)
                && (bestKey is null || key.Length > bestKey.Length))
            {
                bestKey = key;
            }
        }

        return bestKey is null ? null : BrandAliases[bestKey];
    }

    private static string Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();
    }
}
