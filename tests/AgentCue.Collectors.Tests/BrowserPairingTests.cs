using System.Net;
using System.Text;
using System.Text.Json;
using AgentCue.Collectors.Http;
using AgentCue.Core.Config;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 浏览器扩展「一键配对」接口的测试。
/// <para>
/// 安全边界是本次改动的核心，因此每个拒绝路径都要有独立断言：
/// 非扩展 Origin 拦截、用户拒绝返回 403、CORS 不再对普通网页放行、
/// 已配对扩展不重复弹窗。
/// </para>
/// 全部走真实回环监听，<c>EnableDiagnosticsLog=false</c> 保证零污染。
/// </summary>
public class BrowserPairingTests
{
    private const string Token = "pair-test-token-abc123";
    private const string ExtensionOrigin = "chrome-extension://abcdefghijklmnopabcdefghijklmnop";

    private static RulesConfig Config()
    {
        return new RulesConfig
        {
            HttpPort = 0,
            AuthToken = Token,
            EnableDiagnosticsLog = false
        };
    }

    /// <summary>记录调用次数的确认回调，用于验证「不重复弹窗」。</summary>
    private sealed class CountingPrompt : IBrowserPairingPrompt
    {
        private readonly bool _allow;

        public CountingPrompt(bool allow)
        {
            _allow = allow;
        }

        public int Calls { get; private set; }

        public Task<bool> ConfirmAsync(string extensionOrigin, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_allow);
        }
    }

    [Fact]
    public async Task ExtensionOrigin_AllowedPairing_ReturnsToken()
    {
        var prompt = new CountingPrompt(allow: true);
        var collector = new HttpHookCollector(Config(), prompt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var response = await Pair(http, ExtensionOrigin);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var body = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            Assert.Equal("paired", document.RootElement.GetProperty("status").GetString());
            Assert.Equal(Token, document.RootElement.GetProperty("token").GetString());

            Assert.Equal(1, prompt.Calls);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>用户点「拒绝」时必须返回 403，且不泄露令牌。</summary>
    [Fact]
    public async Task UserDenied_Returns403_WithoutToken()
    {
        var prompt = new CountingPrompt(allow: false);
        var collector = new HttpHookCollector(Config(), prompt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var response = await Pair(http, ExtensionOrigin);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
            Assert.Contains("pairing_denied", body, StringComparison.Ordinal);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>普通网页 Origin 必须被直接拦截，连确认框都不该弹。</summary>
    [Theory]
    [InlineData("https://evil.com")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost")]
    [InlineData("file://")]
    [InlineData("")]
    [InlineData(null)]
    public async Task NonExtensionOrigin_IsRejected_WithoutPrompting(string? origin)
    {
        var prompt = new CountingPrompt(allow: true);
        var collector = new HttpHookCollector(Config(), prompt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var response = await Pair(http, origin);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
            Assert.Contains("origin_not_allowed", body, StringComparison.Ordinal);

            // 关键：普通网页连弹窗机会都不该有。
            Assert.Equal(0, prompt.Calls);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 伪装成扩展的恶意 Origin（把 chrome-extension:// 塞进路径）不能被放行。
    /// </summary>
    [Theory]
    [InlineData("https://evil.com/chrome-extension://abc")]
    [InlineData("https://chrome-extension.evil.com")]
    public async Task SpoofedExtensionOrigin_IsRejected(string origin)
    {
        var prompt = new CountingPrompt(allow: true);
        var collector = new HttpHookCollector(Config(), prompt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var response = await Pair(http, origin);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(0, prompt.Calls);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>已配对过的扩展再次请求时直接下发，不重复弹窗。</summary>
    [Fact]
    public async Task AlreadyPaired_DoesNotPromptAgain()
    {
        var prompt = new CountingPrompt(allow: true);
        var collector = new HttpHookCollector(Config(), prompt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var first = await Pair(http, ExtensionOrigin);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            var second = await Pair(http, ExtensionOrigin);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            // 只弹一次。
            Assert.Equal(1, prompt.Calls);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// CORS 收紧验证：预检只回显合法扩展 Origin，绝不再返回 <c>*</c>。
    /// </summary>
    [Fact]
    public async Task Preflight_FromExtension_EchoesOrigin_NotWildcard()
    {
        var collector = new HttpHookCollector(Config(), new CountingPrompt(true));
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/events");
            preflight.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);

            var response = await http.SendAsync(preflight);

            Assert.True((int)response.StatusCode is >= 200 and < 300);

            var allowOrigin = response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
                ? string.Join(",", values)
                : null;

            Assert.Equal(ExtensionOrigin, allowOrigin);
            Assert.NotEqual("*", allowOrigin);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>普通网页的预检必须被拒，且不带任何 CORS 授权头。</summary>
    [Fact]
    public async Task Preflight_FromWebPage_IsForbidden()
    {
        var collector = new HttpHookCollector(Config(), new CountingPrompt(true));
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/events");
            preflight.Headers.TryAddWithoutValidation("Origin", "https://evil.com");

            var response = await http.SendAsync(preflight);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(response.Headers.TryGetValues("Access-Control-Allow-Origin", out _));
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 配对拿到的 Token 必须能直接用于 <c>/api/events</c>，形成完整闭环。
    /// </summary>
    [Fact]
    public async Task PairedToken_IsAcceptedByEventEndpoint()
    {
        var collector = new HttpHookCollector(Config(), new CountingPrompt(true));
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var pairResponse = await Pair(http, ExtensionOrigin);
            Assert.Equal(HttpStatusCode.OK, pairResponse.StatusCode);

            var body = await pairResponse.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var token = document.RootElement.GetProperty("token").GetString();
            Assert.NotNull(token);

            var eventRequest = new HttpRequestMessage(HttpMethod.Post, "/api/events")
            {
                Content = new StringContent(
                    """{"SourceId":"chatgpt","ContextKey":"browser-tab:1","Title":"测试","Kind":"completed"}""",
                    Encoding.UTF8,
                    "application/json")
            };
            eventRequest.Headers.TryAddWithoutValidation("X-AgentCue-Token", token);
            eventRequest.Headers.TryAddWithoutValidation("Origin", ExtensionOrigin);

            var eventResponse = await http.SendAsync(eventRequest);
            Assert.Equal(HttpStatusCode.Accepted, eventResponse.StatusCode);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>没有注入确认回调时（无人值守场景），按拒绝处理，绝不静默放行。</summary>
    [Fact]
    public async Task WithoutPrompt_IsRejected()
    {
        var collector = new HttpHookCollector(Config());
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var response = await Pair(http, ExtensionOrigin);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    private static HttpClient NewClient(int port)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        http.DefaultRequestHeaders.ExpectContinue = false;
        http.DefaultRequestHeaders.ConnectionClose = true;
        return http;
    }

    private static async Task<HttpResponseMessage> Pair(HttpClient http, string? origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/pair")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await http.SendAsync(request);
    }
}
