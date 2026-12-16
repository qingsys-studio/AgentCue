using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class FeedbackClientTests
{
    [Fact]
    public async Task Submit_SerializesLedgerContract()
    {
        string? body = null;
        using var client = new FeedbackClient("https://example.test/api/v1/feedback", new StubHandler(request =>
        {
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));

        var result = await client.SubmitAsync(new FeedbackPayload
        {
            AppVersion = "0.0.1",
            OsVersion = "Windows 10",
            Category = "feature",
            Content = "please add a shortcut",
            Contact = "user@example.test",
            DiagnosticSummary = "self-check ok"
        });

        Assert.True(result.Succeeded);
        Assert.Equal(204, result.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(body));
        using var document = JsonDocument.Parse(body!);
        var root = document.RootElement;
        Assert.Equal("agentcue", root.GetProperty("appId").GetString());
        Assert.Equal("0.0.1", root.GetProperty("appVersion").GetString());
        Assert.Equal("Windows 10", root.GetProperty("osVersion").GetString());
        Assert.Equal("feature", root.GetProperty("category").GetString());
        Assert.Equal("please add a shortcut", root.GetProperty("content").GetString());
        Assert.Equal("user@example.test", root.GetProperty("contact").GetString());
        Assert.Equal("self-check ok", root.GetProperty("diagnosticSummary").GetString());
    }

    [Fact]
    public async Task Submit_EmptyEndpointOrHttp500_ReturnsFailure()
    {
        using var unconfigured = new FeedbackClient(null, new StubHandler(_ => throw new InvalidOperationException("should not send")));
        var missing = await unconfigured.SubmitAsync(new FeedbackPayload { Content = "hello", Category = "bug" });
        Assert.False(missing.Succeeded);
        Assert.Equal("endpoint-not-configured", missing.Reason);

        using var client = new FeedbackClient("https://example.test/api/v1/feedback", new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("nope", Encoding.UTF8, "text/plain")
            }));
        var failed = await client.SubmitAsync(new FeedbackPayload { Content = "hello", Category = "ux" });
        Assert.False(failed.Succeeded);
        Assert.Equal(500, failed.StatusCode);
        Assert.Equal("http-500", failed.Reason);
    }

    [Fact]
    public void BuildSanitizedText_RedactsSecretsInDiagnosticSummary()
    {
        const string secretUrl = "https://dummy_user:dummy_pass@api.example.com/hook?token=abc123xyz&tab=main";
        var text = FeedbackClient.BuildSanitizedText(new FeedbackPayload
        {
            AppVersion = "0.0.1",
            OsVersion = "Windows",
            Category = "bug",
            Content = "see " + secretUrl,
            DiagnosticSummary = secretUrl
        });

        Assert.Contains("tab=main", text, StringComparison.Ordinal);
        Assert.DoesNotContain("dummy_user", text, StringComparison.Ordinal);
        Assert.DoesNotContain("dummy_pass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123xyz", text, StringComparison.Ordinal);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_respond(request));
        }
    }
}
