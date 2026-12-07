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
            AuthToken = "abc123token"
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
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }
}
