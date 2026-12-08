using AgentCue.Collectors.Notifications;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// Toast 文本的"等待用户操作"语义识别。纯逻辑测试，不触读任何系统状态。
/// </summary>
public class ToastKindClassificationTests
{
    private static ToastPayloadParser Parser()
    {
        return new ToastPayloadParser(
        [
            "gemini", "chatgpt", "openai", "claude", "deepseek", "workbuddy",
            "cursor", "codex", "kimi", "qwen", "doubao", "perplexity", "poe"
        ]);
    }

    [Fact]
    public void WorkBuddyWaitingForConfirmation_IsActionRequired()
    {
        // 真实场景：WorkBuddy 的待确认气泡。
        var xml = Toast("<text>WorkBuddy</text><text>任务等待确认，请处理</text>");
        var result = Parser().Parse("WorkBuddy.WorkBuddy", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.ActionRequired, result.Toast!.Kind);

        var evt = ToEvent(result.Toast!);
        Assert.True(evt.IsActionRequired);
    }

    [Theory]
    [InlineData("等待确认")]
    [InlineData("等待批准")]
    [InlineData("请处理")]
    [InlineData("请确认")]
    [InlineData("需要确认")]
    [InlineData("待审批")]
    public void ChineseConfirmationPhrases_AreActionRequired(string phrase)
    {
        var xml = Toast($"<text>WorkBuddy</text><text>{phrase}</text>");
        var result = Parser().Parse("WorkBuddy.WorkBuddy", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.ActionRequired, result.Toast!.Kind);
    }

    [Theory]
    [InlineData("Waiting for your approval")]
    [InlineData("Permission required to run this command")]
    [InlineData("Please confirm the destructive action")]
    [InlineData("Action Required")]
    [InlineData("Cursor needs your input")]
    public void EnglishConfirmationPhrases_AreActionRequired_CaseInsensitive(string phrase)
    {
        var xml = Toast($"<text>Cursor</text><text>{phrase}</text>");
        var result = Parser().Parse("Anysphere.Cursor", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.ActionRequired, result.Toast!.Kind);
    }

    [Fact]
    public void PhraseInTitle_IsAlsoRecognized()
    {
        var xml = Toast("<text>等待确认</text><text>Cursor</text>");
        var result = Parser().Parse("Anysphere.Cursor", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.ActionRequired, result.Toast!.Kind);
    }

    [Theory]
    [InlineData("任务已完成")]
    [InlineData("回复已生成")]
    [InlineData("All tests passed")]
    [InlineData("Build succeeded in 12s")]
    public void PlainCompletionText_StaysCompleted(string body)
    {
        var xml = Toast($"<text>Cursor</text><text>{body}</text>");
        var result = Parser().Parse("Anysphere.Cursor", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.Completed, result.Toast!.Kind);
    }

    [Fact]
    public void ClassifyKind_UsesOnlyTheTwoLegalValues()
    {
        Assert.Equal(AgentTaskKind.ActionRequired, ToastPayloadParser.ClassifyKind("等待确认", null));
        Assert.Equal(AgentTaskKind.ActionRequired, ToastPayloadParser.ClassifyKind(null, "approval needed"));
        Assert.Equal(AgentTaskKind.Completed, ToastPayloadParser.ClassifyKind(null, null));
        Assert.Equal(AgentTaskKind.Completed, ToastPayloadParser.ClassifyKind("", "  "));
    }

    [Fact]
    public void HasActionRequiredSemantics_IgnoresOverBroadWords()
    {
        // "allow" / "ok" 这类词过于宽泛，若纳入判定会把大量完成消息误标成催办。
        Assert.False(ToastPayloadParser.HasActionRequiredSemantics("Merged, all good ok"));
        Assert.True(ToastPayloadParser.HasActionRequiredSemantics("Permission denied by policy"));
    }

    private static AgentTaskEvent ToEvent(ParsedToast toast)
    {
        return new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            toast.SourceId,
            "toast:test",
            toast.Title,
            toast.Subtitle,
            AgentTaskState.Completed,
            DateTimeOffset.UtcNow,
            toast.RouteType,
            new Dictionary<string, string>(toast.RoutePayload),
            toast.Kind);
    }

    [Theory]
    [InlineData("Allow command execution?")]
    [InlineData("allow command to run")]
    [InlineData("Allow execution of this script")]
    [InlineData("Grant access to the folder")]
    [InlineData("Cursor needs your input")]
    [InlineData("Run command?")]
    [InlineData("Approve command to continue")]
    public void MultiWordApprovalPhrases_AreActionRequired(string phrase)
    {
        // P1-3 回归：审批类措辞常常不含 approval/permission/confirm，
        // 必须靠高置信度多词短语识别，否则会被当成完成类吞掉。
        var xml = Toast($"<text>Cursor</text><text>{phrase}</text>");
        var result = Parser().Parse("Anysphere.Cursor", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.ActionRequired, result.Toast!.Kind);
    }

    [Theory]
    [InlineData("All tests passed, ok")]
    [InlineData("Updated allowlist")]
    [InlineData("Allowed 3 hosts in config")]
    [InlineData("Build ok, merge when ready")]
    public void IsolatedAllowOrOkWords_StayCompleted(string phrase)
    {
        // 反向回归：孤立的 allow / ok 不能触发催办，否则纯完成消息会被误标。
        var xml = Toast($"<text>Cursor</text><text>{phrase}</text>");
        var result = Parser().Parse("Anysphere.Cursor", xml);

        Assert.Equal(ToastMatchKind.Accepted, result.Kind);
        Assert.Equal(AgentTaskKind.Completed, result.Toast!.Kind);
    }

    private static string Toast(string inner)
    {
        return "<toast><visual><binding template=\"ToastGeneric\">" + inner + "</binding></visual></toast>";
    }
}