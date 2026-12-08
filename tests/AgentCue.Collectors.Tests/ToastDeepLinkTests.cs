using AgentCue.Collectors.Notifications;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// Toast 载荷里的"精确跳转线索"提取：
/// <list type="bullet">
///   <item>协议深度链接（仅白名单协议）</item>
///   <item>浏览器标签页标题与站点域名</item>
/// </list>
/// 全部为纯逻辑断言，不读取任何系统状态。
/// </summary>
public class ToastDeepLinkTests
{
    private static ToastPayloadParser Parser()
    {
        return new ToastPayloadParser(
        [
            "gemini", "chatgpt", "openai", "claude", "deepseek", "workbuddy",
            "cursor", "codex", "kimi", "qwen", "doubao", "perplexity", "poe"
        ]);
    }

    /// <summary>Windows 实际写入的 WorkBuddy Toast（含协议深度链接）。</summary>
    private const string WorkBuddyXml = """
        <toast launch="workbuddy://task-notification?sessionId=8f3c1a2b-77de-4c19-9a55-0b2f6e1d4c30&amp;taskId=42" activationType="protocol">
          <visual><binding template="ToastGeneric">
            <text>WorkBuddy</text>
            <text>任务已完成，点击查看结果</text>
          </binding></visual>
        </toast>
        """;

    /// <summary>Chrome 的 Gemini 通知：launch 是管道分隔串，attribution 里有站点域名。</summary>
    private const string ChromeGeminiXml = """
        <toast launch="0|1|Default|Chrome|0|https://gemini.google.com/app/abcdef|Gemini|1" activationType="foreground">
          <visual><binding template="ToastGeneric">
            <text>Gemini</text>
            <text>回复已生成</text>
            <text placement="attribution">gemini.google.com</text>
          </binding></visual>
        </toast>
        """;

    private const string ChromeChatGptXml = """
        <toast launch="0|1|Default|Chrome|0|https://chatgpt.com/c/12345|ChatGPT|1" activationType="foreground">
          <visual><binding template="ToastGeneric">
            <text>ChatGPT</text>
            <text>已回复你的问题</text>
            <text placement="attribution">chatgpt.com</text>
          </binding></visual>
        </toast>
        """;

    [Fact]
    public void WorkBuddyLaunchUri_IsExtractedFromRealToast()
    {
        var result = Parser().Parse("WorkBuddy.WorkBuddy", WorkBuddyXml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.NotNull(result.Toast);
        Assert.Equal(
            "workbuddy://task-notification?sessionId=8f3c1a2b-77de-4c19-9a55-0b2f6e1d4c30&taskId=42",
            result.Toast!.LaunchUri);

        // 同时写进 RoutePayload，供路由层直接取用（键名与既有键共存）。
        Assert.Equal(result.Toast.LaunchUri, result.Toast.RoutePayload["launchUri"]);
        Assert.Equal("workbuddy", result.Toast.RoutePayload["appHint"]);
    }

    [Fact]
    public void WorkBuddySessionId_SurvivesExtraction()
    {
        var launch = ToastPayloadParser.ExtractLaunch(WorkBuddyXml);

        Assert.NotNull(launch);
        Assert.Contains("sessionId=", launch!, StringComparison.Ordinal);
        Assert.Equal(launch, ToastPayloadParser.FilterLaunchUri(launch));
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("http://example.com/evil")]
    [InlineData("https://example.com/evil")]
    [InlineData("javascript:alert(1)")]
    [InlineData("cmd")]
    [InlineData("ms-settings:privacy")]
    [InlineData("workbuddyx://task")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void NonWhitelistedLaunch_IsRejected(string? launch)
    {
        Assert.Null(ToastPayloadParser.FilterLaunchUri(launch));
    }

    [Fact]
    public void LaunchWithControlCharacters_IsRejected()
    {
        // 换行 / NUL 常用于把额外参数塞进命令行，必须整条丢弃。
        Assert.Null(ToastPayloadParser.FilterLaunchUri("workbuddy://task\r\n--evil"));
        Assert.Null(ToastPayloadParser.FilterLaunchUri("workbuddy://task\u0000"));
    }

    [Fact]
    public void OverlongLaunch_IsRejected()
    {
        var huge = "workbuddy://task?id=" + new string('a', ToastPayloadParser.MaxLaunchUriLength);

        Assert.Null(ToastPayloadParser.FilterLaunchUri(huge));
    }

    [Fact]
    public void FileProtocolToast_ProducesNoLaunchUri()
    {
        const string hostile = """
            <toast launch="file:///C:/Windows/System32/cmd.exe" activationType="protocol">
              <visual><binding template="ToastGeneric">
                <text>WorkBuddy</text><text>任务已完成</text>
              </binding></visual>
            </toast>
            """;

        var result = Parser().Parse("WorkBuddy.WorkBuddy", hostile);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Null(result.Toast!.LaunchUri);
        Assert.False(result.Toast.RoutePayload.ContainsKey("launchUri"));
    }

    [Fact]
    public void ChromeGemini_ExtractsTabTitleAndDomain()
    {
        var result = Parser().Parse("Chrome", ChromeGeminiXml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        var toast = result.Toast!;
        Assert.Equal("web", toast.SourceId);
        Assert.Equal("chrome", toast.RoutePayload["appHint"]);

        // tabTitle 取通知标题，tabDomain 取 attribution 里的站点域名。
        Assert.Equal("Gemini", toast.TabTitle);
        Assert.Equal("Gemini", toast.RoutePayload["tabTitle"]);
        Assert.Equal("gemini.google.com", toast.TabDomain);
        Assert.Equal("gemini.google.com", toast.RoutePayload["tabDomain"]);

        // 浏览器通知不带协议直达链接。
        Assert.Null(toast.LaunchUri);
    }

    [Fact]
    public void ChromeChatGpt_ExtractsTabTitleAndDomain()
    {
        var result = Parser().Parse("Chrome", ChromeChatGptXml);

        var toast = result.Toast!;
        Assert.Equal("ChatGPT", toast.TabTitle);
        Assert.Equal("chatgpt.com", toast.TabDomain);
        Assert.Equal("chatgpt.com", toast.RoutePayload["tabDomain"]);
    }

    [Fact]
    public void ChromeWithoutAttribution_FallsBackToLaunchUrlHost()
    {
        // 没有 attribution 文本时，从管道分隔的 launch 里挖主机名作为补充线索。
        const string xml = """
            <toast launch="0|1|Default|Chrome|0|https://chat.deepseek.com/a/chat/s/xyz|DeepSeek|1">
              <visual><binding template="ToastGeneric">
                <text>DeepSeek</text><text>回复已生成</text>
              </binding></visual>
            </toast>
            """;

        var toast = Parser().Parse("Chrome", xml).Toast!;

        Assert.Equal("chat.deepseek.com", toast.TabDomain);
        Assert.Equal("DeepSeek", toast.TabTitle);
    }

    [Fact]
    public void MsEdge_ExtractsDomainToo()
    {
        const string xml = """
            <toast launch="https://claude.ai/chat/abc" activationType="foreground">
              <visual><binding template="ToastGeneric">
                <text>Claude</text><text>回复已生成</text>
                <text placement="attribution">claude.ai</text>
              </binding></visual>
            </toast>
            """;

        var toast = Parser().Parse(
            "Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App",
            xml).Toast!;

        Assert.Equal("msedge", toast.RoutePayload["appHint"]);
        Assert.Equal("claude.ai", toast.TabDomain);
        Assert.Equal("Claude", toast.TabTitle);
    }

    [Fact]
    public void NonBrowserToast_HasNoTabHints()
    {
        // 桌面客户端没有"标签页"概念，不应写入 tabTitle / tabDomain。
        const string xml = """
            <toast>
              <visual><binding template="ToastGeneric">
                <text>WorkBuddy</text><text>任务已完成</text>
              </binding></visual>
            </toast>
            """;

        var toast = Parser().Parse("WorkBuddy.WorkBuddy", xml).Toast!;

        Assert.Null(toast.TabTitle);
        Assert.Null(toast.TabDomain);
        Assert.False(toast.RoutePayload.ContainsKey("tabTitle"));
        Assert.False(toast.RoutePayload.ContainsKey("tabDomain"));
    }

    [Theory]
    [InlineData("https://gemini.google.com/app", "gemini.google.com")]
    [InlineData("gemini.google.com", "gemini.google.com")]
    [InlineData("GEMINI.Google.COM/", "gemini.google.com")]
    [InlineData("www.chatgpt.com:443/x", "www.chatgpt.com")]
    public void NormalizeDomain_ProducesBareLowercaseHost(string input, string expected)
    {
        Assert.Equal(expected, ToastPayloadParser.NormalizeDomain(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("not a domain")]
    public void NormalizeDomain_RejectsNonHostValues(string input)
    {
        Assert.Null(ToastPayloadParser.NormalizeDomain(input));
    }

    [Fact]
    public void MalformedXml_DoesNotThrowOnDeepLinkHelpers()
    {
        Assert.Null(ToastPayloadParser.ExtractLaunch("<toast launch="));
        Assert.Null(ToastPayloadParser.ExtractAttributionDomain("<toast><text placement="));
        Assert.Null(ToastPayloadParser.ExtractDomainFromLaunch(null));
    }

    [Theory]
    [InlineData("workbuddy:////evil")]
    [InlineData("workbuddy://///evil")]
    [InlineData("workbuddy:///x")]
    [InlineData("workbuddy://")]
    public void MalformedOrHostlessLaunch_IsRejected(string launch)
    {
        // P2-5：畸形多斜杠与空主机名在 Uri 里会被宽松解析成合法对象，必须显式拒绝。
        Assert.Null(ToastPayloadParser.FilterLaunchUri(launch));
        Assert.True(
            ToastPayloadParser.HasMalformedSlashes(launch) || !HasHost(launch),
            "应当因多斜杠或空主机名被拒: " + launch);
    }

    [Theory]
    [InlineData("workbuddy://task-notification?sessionId=abc")]
    [InlineData("workbuddy://task/42")]
    public void WellFormedLaunch_IsAccepted(string launch)
    {
        Assert.Equal(launch, ToastPayloadParser.FilterLaunchUri(launch));
        Assert.False(ToastPayloadParser.HasMalformedSlashes(launch));
    }

    private static bool HasHost(string uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.Host);
    }
}
