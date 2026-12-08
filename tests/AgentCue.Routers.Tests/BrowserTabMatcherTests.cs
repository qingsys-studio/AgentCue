using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

/// <summary>
/// 标签页匹配打分器（纯逻辑）与浏览器线索判定的测试。
/// 不依赖任何真实浏览器进程。
/// </summary>
public class BrowserTabMatcherTests
{
    private static BrowserTabHint Hint(string? title = null, string? domain = null, string? appHint = "chrome")
    {
        return new BrowserTabHint(title, domain, appHint);
    }

    [Fact]
    public void SelectsGeminiTab_ByTitle()
    {
        string[] tabs = ["GitHub", "Google Gemini", "YouTube", "ChatGPT"];

        var index = BrowserTabMatcher.SelectBestIndex(tabs, Hint("Gemini", "gemini.google.com"));

        Assert.Equal(1, index);
    }

    [Fact]
    public void SelectsChatGptTab_ByTitle()
    {
        string[] tabs = ["GitHub", "Google Gemini", "YouTube", "ChatGPT"];

        var index = BrowserTabMatcher.SelectBestIndex(tabs, Hint("ChatGPT", "chatgpt.com"));

        Assert.Equal(3, index);
    }

    [Fact]
    public void SelectsClaudeAndDeepSeekTabs()
    {
        string[] tabs = ["GitHub", "Claude", "DeepSeek - 对话"];

        Assert.Equal(1, BrowserTabMatcher.SelectBestIndex(tabs, Hint("Claude", "claude.ai")));
        Assert.Equal(2, BrowserTabMatcher.SelectBestIndex(tabs, Hint("DeepSeek", "chat.deepseek.com")));
    }

    [Fact]
    public void FallsBackToDomainKeyword_WhenTitleDiffers()
    {
        // 通知标题被客户端改写（多语言等），但域名线索仍能精准定位。
        string[] tabs = ["GitHub", "Google Gemini", "YouTube"];

        var index = BrowserTabMatcher.SelectBestIndex(tabs, Hint("New chat", "gemini.google.com"));

        Assert.Equal(1, index);
    }

    [Fact]
    public void FallsBackToBrandAlias_WhenOnlyBrandIsKnown()
    {
        // 标题与域名都拿不到有效关键词时，靠品牌别名兜底。
        string[] tabs = ["GitHub", "Bard 实验版", "YouTube"];

        var index = BrowserTabMatcher.SelectBestIndex(tabs, Hint(null, null));

        // 无任何线索时绝不能乱切。
        Assert.Equal(-1, index);

        var withTitle = BrowserTabMatcher.SelectBestIndex(tabs, Hint("gemini", null));
        Assert.Equal(1, withTitle);
    }

    [Fact]
    public void ReturnsNoMatch_WhenNothingRelated()
    {
        string[] tabs = ["GitHub", "YouTube", "Stack Overflow"];

        Assert.Equal(
            BrowserTabMatcher.NoMatch,
            BrowserTabMatcher.SelectBestIndex(tabs, Hint("Gemini", "gemini.google.com")));
    }

    [Fact]
    public void ReturnsNoMatch_WhenTabListEmpty()
    {
        Assert.Equal(
            BrowserTabMatcher.NoMatch,
            BrowserTabMatcher.SelectBestIndex([], Hint("Gemini", "gemini.google.com")));
    }

    [Fact]
    public void HandlesNullAndEmptyInputs()
    {
        Assert.Equal(BrowserTabMatcher.NoMatch, BrowserTabMatcher.SelectBestIndex(null, Hint("Gemini")));
        Assert.Equal(
            BrowserTabMatcher.NoMatch,
            BrowserTabMatcher.SelectBestIndex(["", "  "], Hint("Gemini", "gemini.google.com")));
    }

    [Fact]
    public void ScoringWeights_AreTitleOverDomainOverBrand()
    {
        const string tab = "Google Gemini";

        var titleScore = BrowserTabMatcher.Score(tab, "Gemini", null, null);
        var domainScore = BrowserTabMatcher.Score(tab, null, "gemini", null);
        var brandScore = BrowserTabMatcher.Score(tab, null, null, ["gemini"]);

        Assert.Equal(BrowserTabMatcher.TitleScore, titleScore);
        Assert.Equal(BrowserTabMatcher.DomainScore, domainScore);
        Assert.Equal(BrowserTabMatcher.BrandScore, brandScore);
        Assert.True(titleScore > domainScore);
        Assert.True(domainScore > brandScore);
    }

    [Fact]
    public void Score_IsCaseInsensitive()
    {
        Assert.True(BrowserTabMatcher.Score("GOOGLE GEMINI", "gemini", null, null) > 0);
        Assert.True(BrowserTabMatcher.Score("google gemini", "GEMINI", null, null) > 0);
    }

    [Theory]
    [InlineData("gemini.google.com", "gemini")]
    [InlineData("chatgpt.com", "chatgpt")]
    [InlineData("claude.ai", "claude")]
    [InlineData("chat.deepseek.com", "deepseek")]
    [InlineData("chat.openai.com", "openai")]
    public void DomainKeyword_PicksBrandLabel(string domain, string expected)
    {
        Assert.Equal(expected, BrowserTabMatcher.DomainKeyword(domain));
    }

    [Fact]
    public void DomainKeyword_ReturnsNullForEmpty()
    {
        Assert.Null(BrowserTabMatcher.DomainKeyword(null));
        Assert.Null(BrowserTabMatcher.DomainKeyword(""));
        Assert.Null(BrowserTabMatcher.DomainKeyword("  "));
    }

    [Fact]
    public void PreferredTabIsStable_WhenMultipleCandidatesScore()
    {
        // 两个标签都含 "gemini"，但精确标题命中的那个得分更高。
        string[] tabs = ["Gemini 帮助文档", "Gemini"];

        var index = BrowserTabMatcher.SelectBestIndex(tabs, Hint("Gemini", "gemini.google.com"));

        // 两者标题都包含 "Gemini" → 同分，取下标靠前者。
        Assert.Equal(0, index);
    }

    [Theory]
    [InlineData("chrome", true)]
    [InlineData("Chrome", true)]
    [InlineData("msedge", true)]
    [InlineData("edge", true)]
    [InlineData("firefox", false)]
    [InlineData("workbuddy", false)]
    [InlineData(null, false)]
    public void IsChromiumAppHint_OnlyAllowsChromeAndEdge(string? appHint, bool expected)
    {
        Assert.Equal(expected, BrowserTabMatcher.IsChromiumAppHint(appHint));
    }

    [Fact]
    public void HintFromPayload_ReadsAllThreeKeys()
    {
        var hint = BrowserTabHint.FromPayload(new Dictionary<string, string>
        {
            ["tabTitle"] = "Gemini",
            ["tabDomain"] = "gemini.google.com",
            ["appHint"] = "chrome"
        });

        Assert.Equal("Gemini", hint.TabTitle);
        Assert.Equal("gemini.google.com", hint.TabDomain);
        Assert.Equal("chrome", hint.AppHint);
        Assert.False(hint.IsEmpty);
        Assert.True(hint.IsChromiumBrowser());
    }

    [Fact]
    public void HintFromPayload_IsEmptyForMissingOrBlankValues()
    {
        Assert.True(BrowserTabHint.FromPayload(null).IsEmpty);
        Assert.True(BrowserTabHint.FromPayload(new Dictionary<string, string>()).IsEmpty);
        Assert.True(
            BrowserTabHint.FromPayload(new Dictionary<string, string>
            {
                ["tabTitle"] = "  ",
                ["tabDomain"] = "",
                ["appHint"] = null!
            }).IsEmpty);
    }
}
