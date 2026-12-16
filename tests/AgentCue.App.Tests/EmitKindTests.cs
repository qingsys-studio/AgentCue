using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using AgentCue.App.Services;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;

namespace AgentCue.App.Tests;

/// <summary>
/// <c>--kind</c> 参数的行为测试：透传到 HTTP 载荷、非法值回落、
/// 以及 wait 类事件不会产生自相矛盾的标题。
/// 全部使用临时沙箱与假的 HttpMessageHandler，绝不触碰真实配置。
/// </summary>
public class EmitKindTests
{
    private static readonly string[] BaseArgs = ["--emit", "--source", "claude", "--route", "app-window"];

    [Fact]
    public void ActionRequired_PassesThroughToPayload()
    {
        var payload = EmitCommandHandler.BuildPayload(
            [.. BaseArgs, "--kind", "action-required"],
            null);

        Assert.NotNull(payload);
        Assert.Equal(AgentTaskKind.ActionRequired, payload!["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void ActionRequired_SupportsEqualsSyntax()
    {
        var payload = EmitCommandHandler.BuildPayload([.. BaseArgs, "--kind=action-required"], null);

        Assert.Equal(AgentTaskKind.ActionRequired, payload!["Kind"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("COMPLETED")]
    public void Completed_IsAcceptedExplicitly(string kind)
    {
        var payload = EmitCommandHandler.BuildPayload([.. BaseArgs, "--kind", kind], null);

        Assert.Equal(AgentTaskKind.Completed, payload!["Kind"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("waiting")]      // 不存在的类别
    [InlineData("action-requird")] // 拼写错误
    [InlineData("")]             // 空值
    [InlineData("   ")]          // 空白
    public void InvalidValue_FallsBackToCompleted(string kind)
    {
        var payload = EmitCommandHandler.BuildPayload([.. BaseArgs, "--kind", kind], null);

        Assert.Equal(AgentTaskKind.Completed, payload!["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void Running_PassesThrough_AndDoesNotClaimCompleted()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running"],
            """{ "prompt": "ship the patch" }""",
            emptyTerminal());

        Assert.NotNull(payload);
        Assert.Equal(AgentTaskKind.Running, payload!["Kind"]!.GetValue<string>());
        Assert.Equal("Running", payload["State"]!.GetValue<string>());
        Assert.Equal("ship the patch", payload["Title"]!.GetValue<string>());
        Assert.NotEqual("任务已完成", payload["Title"]!.GetValue<string>());
    }

    [Fact]
    public void Running_SupportsEqualsSyntax()
    {
        var payload = EmitCommandHandler.BuildPayload(
            [.. BaseArgs, "--kind=RUNNING"],
            """{ "prompt": "ship the patch" }""");

        Assert.Equal(AgentTaskKind.Running, payload!["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void MissingKind_DefaultsToCompleted()
    {
        var payload = EmitCommandHandler.BuildPayload(BaseArgs, null);

        Assert.Equal(AgentTaskKind.Completed, payload!["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void ActionRequiredWithoutTitle_DoesNotClaimTaskCompleted()
    {
        // 待确认事件没带标题时，卡片若显示"任务已完成"就自相矛盾。
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "action-required"],
            null,
            emptyTerminal());

        var title = payload!["Title"]!.GetValue<string>();
        Assert.NotEqual("任务已完成", title);
        Assert.False(string.IsNullOrWhiteSpace(title));
    }

    [Fact]
    public void CompletedWithoutTitle_KeepsDefaultCompletedTitle()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace"],
            null);

        Assert.Contains(payload!["Title"]!.GetValue<string>(), new[] { "任务已完成", "Task completed" });
    }

    [Fact]
    public void ExplicitTitle_WinsOverKindDefault()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal", "--kind", "action-required", "--title", "OpenCode 等待确认"],
            null,
            emptyTerminal());

        Assert.Equal("OpenCode 等待确认", payload!["Title"]!.GetValue<string>());
    }

    [Fact]
    public void ResolveKind_NormalizesUnknownDictionaryValues()
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = "ACTION-REQUIRED"
        };

        Assert.Equal(AgentTaskKind.ActionRequired, EmitCommandHandler.ResolveKind(options));
        Assert.Equal(AgentTaskKind.Completed, EmitCommandHandler.ResolveKind(new Dictionary<string, string>()));
    }

    [Fact]
    public async Task ActionRequired_ReachesHttpPayload()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-kind-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            Directory.CreateDirectory(paths.ConfigDirectory);
            File.WriteAllText(paths.RulesFilePath, """{ "HttpPort": 19801, "AuthToken": "kind-token" }""");

            var handler = new CapturingHandler();
            using var http = new HttpClient(handler);

            await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "claude", "--route", "app-window", "--kind", "action-required"],
                null,
                http,
                paths,
                readAncestorProcessNames: () => []);

            Assert.NotNull(handler.LastBody);
            var body = JsonNode.Parse(handler.LastBody!);
            Assert.Equal("action-required", body!["Kind"]!.GetValue<string>());
            Assert.Equal("claude", body["SourceId"]!.GetValue<string>());
        }
        finally
        {
            DeleteQuietly(sandbox);
        }
    }

    private static TerminalContextDetector.TerminalContext emptyTerminal()
    {
        return new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, null, null, null, []);
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.Accepted);
        }
    }
}
