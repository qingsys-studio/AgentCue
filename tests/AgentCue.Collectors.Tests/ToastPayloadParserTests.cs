using AgentCue.Collectors.Notifications;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

public class ToastPayloadParserTests
{
    private static ToastPayloadParser Parser()
    {
        return new ToastPayloadParser(
        [
            "gemini", "chatgpt", "openai", "claude", "deepseek", "workbuddy",
            "cursor", "codex", "kimi", "qwen", "doubao", "perplexity", "poe"
        ]);
    }

    [Theory]
    [InlineData("Gemini", "Gemini 已完成回复")]
    [InlineData("ChatGPT", "ChatGPT 有新回复")]
    public void BrowserGeminiAndChatGpt_MapToWebAppWindow(string title, string body)
    {
        var xml = Toast($"<text>{title}</text><text>{body}</text>");
        var result = Parser().Parse("Chrome", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.NotNull(result.Toast);
        Assert.Equal("web", result.Toast!.SourceId);
        Assert.Equal("app-window", result.Toast.RouteType);
        Assert.Equal("chrome", result.Toast.RoutePayload["appHint"]);
        Assert.Equal(title, result.Toast.Title);
        Assert.Equal(title, result.Toast.RoutePayload["titleHint"]);
    }

    [Fact]
    public void EdgeNotification_ResolvesToMsedge()
    {
        var xml = Toast("<text>Claude</text><text>回复已生成</text>");
        var result = Parser().Parse("MicrosoftEdge", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal("msedge", result.Toast!.RoutePayload["appHint"]);
        Assert.Equal("web", result.Toast.SourceId);
    }

    [Theory]
    [InlineData("WorkBuddy", "workbuddy", "workbuddy")]
    [InlineData("DeepSeek", "deepseek", "deepseek")]
    public void DesktopClients_NormalizeSourceAndHint(string appId, string expectedSource, string expectedHint)
    {
        var xml = Toast($"<text>{appId} 任务</text><text>已完成</text>");
        var result = Parser().Parse(appId, xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(expectedSource, result.Toast!.SourceId);
        Assert.Equal(expectedHint, result.Toast.RoutePayload["appHint"]);
        Assert.Equal(appId, result.Toast.Subtitle);
    }

    [Theory]
    [InlineData("WorkBuddy.WorkBuddy", "workbuddy")]
    [InlineData("Chrome", "chrome")]
    [InlineData("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!App", "msedge")]
    [InlineData("Anysphere.Cursor", "cursor")]
    [InlineData("electron.app.Antigravity", "antigravity")]
    public void NormalizeAppHint_MapsRealPrimaryIdsToShortNames(string primaryId, string expected)
    {
        Assert.Equal(expected, ToastPayloadParser.NormalizeAppHint(primaryId));
    }

    [Fact]
    public void MalformedOrHostilePayload_FallsBackToNoText()
    {
        // 非 XML、截断 XML、含非法字符：都必须安全降级而不是抛异常。
        Assert.Empty(ToastPayloadParser.ExtractTexts("not xml at all"));
        Assert.Empty(ToastPayloadParser.ExtractTexts("<toast><visual>"));
        Assert.Empty(ToastPayloadParser.ExtractTexts("<toast>\u0000\u0001</toast>"));
        Assert.Empty(ToastPayloadParser.ExtractTexts(null));
    }

    [Fact]
    public void NamespacedToastXml_StillExtractsTexts()
    {
        const string xml = """
            <toast xmlns="http://schemas.microsoft.com/win/2004/08/notifications">
              <visual><binding template="ToastGeneric">
                <text>ChatGPT</text><text>有新回复</text>
              </binding></visual>
            </toast>
            """;

        var texts = ToastPayloadParser.ExtractTexts(xml);
        Assert.Equal(2, texts.Count);
        Assert.Equal("ChatGPT", texts[0]);

        var result = Parser().Parse("Chrome", xml);
        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal("web", result.Toast!.SourceId);
    }

    [Fact]
    public void UnrelatedNotification_IsFiltered()
    {
        var xml = Toast("<text>系统更新</text><text>Windows 已更新</text>");
        var result = Parser().Parse("Windows.SecurityCenter", xml);

        Assert.Equal(ToastMatchKind.Unrelated, result.Kind);
        Assert.Null(result.Toast);
    }

    [Fact]
    public void SelfNotification_IsFiltered()
    {
        var xml = Toast("<text>AgentCue</text><text>目标窗口已关闭</text>");
        var result = Parser().Parse("AgentCue.App", xml);

        Assert.Equal(ToastMatchKind.SelfNotification, result.Kind);
        Assert.Null(result.Toast);
    }

    [Fact]
    public void MalformedXml_IsReportedWithoutThrowing()
    {
        var result = Parser().Parse("Chrome", "<toast><visual>");

        Assert.Equal(ToastMatchKind.Malformed, result.Kind);
    }

    [Fact]
    public void KeywordInApplicationId_StillMatches()
    {
        var xml = Toast("<text>回复已生成</text>");
        var result = Parser().Parse("DeepSeek.Desktop", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal("deepseek", result.Toast!.SourceId);
    }

    [Fact]
    public void AntigravityAppId_MatchesWithoutKeywordInCallerList()
    {
        // 实机词表可能还没有 antigravity；应用标识本身必须能命中。
        var parser = new ToastPayloadParser(["cursor", "workbuddy"]);
        var completed = parser.Parse(
            "electron.app.Antigravity",
            Toast("<text>Review the diff</text><text>Agent finished the edit</text>"));

        Assert.Equal(ToastMatchKind.Accepted, completed.Kind);
        Assert.Equal("antigravity", completed.Toast!.SourceId);
        Assert.Equal("antigravity", completed.Toast.RoutePayload["appHint"]);
        Assert.Equal(AgentTaskKind.Completed, completed.Toast.Kind);
        Assert.Equal("Review the diff", completed.Toast.Title);

        var waiting = parser.Parse(
            "electron.app.Antigravity",
            Toast("<text>Antigravity</text><text>等待确认</text>"));
        Assert.Equal(AgentTaskKind.ActionRequired, waiting.Toast!.Kind);
    }

    private static string Toast(string inner)
    {
        return "<toast><visual><binding template=\"ToastGeneric\">" + inner + "</binding></visual></toast>";
    }
}
