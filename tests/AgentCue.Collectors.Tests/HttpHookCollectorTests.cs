using System.Net;
using System.Text;
using AgentCue.Collectors.Http;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

public class HttpHookCollectorTests
{
    [Fact]
    public async Task HealthIsOpen_PostRequiresToken_AndValidJsonRaisesEvent()
    {
        var config = new RulesConfig
        {
            HttpPort = 0,
            AuthToken = "abc123token",
            // 测试必须关闭诊断：HttpHookCollector 默认会把日志写进真实 %LOCALAPPDATA%。
            EnableDiagnosticsLog = false
        };
        var collector = new HttpHookCollector(config);
        AgentTaskEvent? received = null;
        collector.EventProduced += (_, evt) => received = evt;
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{collector.BoundPort}/"),
                Timeout = TimeSpan.FromSeconds(5)
            };
            http.DefaultRequestHeaders.ExpectContinue = false;
            http.DefaultRequestHeaders.ConnectionClose = true;

            var health = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Contains("\"status\":\"ok\"", await health.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var missing = new HttpRequestMessage(HttpMethod.Post, "/api/events")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            var missingResponse = await http.SendAsync(missing);
            Assert.Equal(HttpStatusCode.Unauthorized, missingResponse.StatusCode);

            var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/events")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            wrong.Headers.TryAddWithoutValidation("X-AgentCue-Token", "not-the-token");
            var wrongResponse = await http.SendAsync(wrong);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
            Assert.Null(received);

            var body = """
                {
                  "SourceId": "cursor",
                  "ContextKey": "workspace-a",
                  "Title": "重构完成",
                  "Subtitle": "AgentCue",
                  "State": "Completed",
                  "RouteType": "workspace",
                  "RoutePayload": { "workspacePath": "E:/work/demo", "windowHint": "Cursor" }
                }
                """;
            var accepted = new HttpRequestMessage(HttpMethod.Post, "/api/events")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            accepted.Headers.TryAddWithoutValidation("X-AgentCue-Token", config.AuthToken);
            var acceptedResponse = await http.SendAsync(accepted);
            Assert.Equal(HttpStatusCode.Accepted, acceptedResponse.StatusCode);
            Assert.NotNull(received);
            Assert.False(string.IsNullOrWhiteSpace(received.EventId));
            Assert.Equal("cursor", received.SourceId);
            Assert.Equal("workspace-a", received.ContextKey);
            Assert.Equal("重构完成", received.Title);
            Assert.Equal("AgentCue", received.Subtitle);
            Assert.Equal(AgentTaskState.Completed, received.State);
            Assert.Equal("workspace", received.RouteType);
            Assert.Equal("E:/work/demo", received.RoutePayload["workspacePath"]);
            Assert.True(Math.Abs((DateTimeOffset.UtcNow - received.Timestamp).TotalSeconds) < 10);
            // 未显式给出 Kind 的旧客户端载荷必须回落为 completed。
            Assert.Equal(AgentTaskKind.Completed, received.Kind);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("action-required", AgentTaskKind.ActionRequired)]
    [InlineData("ACTION-REQUIRED", AgentTaskKind.ActionRequired)]
    [InlineData("completed", AgentTaskKind.Completed)]
    [InlineData("waiting", AgentTaskKind.Completed)]
    [InlineData("", AgentTaskKind.Completed)]
    public async Task KindField_IsNormalizedIntoEvent(string payloadKind, string expected)
    {
        var config = new RulesConfig
        {
            HttpPort = 0,
            AuthToken = "kind-token-123",
            // 同上：测试路径绝不写真实诊断日志。
            EnableDiagnosticsLog = false
        };
        var collector = new HttpHookCollector(config);
        AgentTaskEvent? received = null;
        collector.EventProduced += (_, evt) => received = evt;
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{collector.BoundPort}/"),
                Timeout = TimeSpan.FromSeconds(5)
            };
            http.DefaultRequestHeaders.ExpectContinue = false;
            http.DefaultRequestHeaders.ConnectionClose = true;

            var body = $$"""
                {
                  "SourceId": "claude",
                  "ContextKey": "session-kind",
                  "Title": "等待批准",
                  "State": "Completed",
                  "RouteType": "terminal",
                  "Kind": "{{payloadKind}}",
                  "RoutePayload": {}
                }
                """;
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/events")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("X-AgentCue-Token", config.AuthToken);

            var response = await http.SendAsync(request);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.NotNull(received);
            Assert.Equal(expected, received!.Kind);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }
}
