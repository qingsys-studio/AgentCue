using System.Net;
using System.Text;
using AgentCue.Collectors.Http;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 浏览器扩展（Manifest V3）投递契约的端到端测试。
/// <para>
/// 扩展用 <c>fetch</c> 从 <c>chrome-extension://</c> 源 POST 到
/// <c>http://127.0.0.1:{port}/api/events</c>，因此必须满足三点：
/// 1) OPTIONS 预检可通（否则浏览器会直接拦掉真正的 POST）；
/// 2) 字段名与 <c>AgentTaskEvent</c> 契约一致；
/// 3) 同一标签页的 running → completed 落到同一张卡上。
/// </para>
/// 全部使用真实回环监听 + 内存断言，<c>EnableDiagnosticsLog=false</c> 保证零污染。
/// </summary>
public class BrowserExtensionEventTests
{
    private const string Token = "browser-bridge-token";

    private static RulesConfig Config()
    {
        return new RulesConfig
        {
            HttpPort = 0,
            AuthToken = Token,
            EnableDiagnosticsLog = false
        };
    }

    /// <summary>
    /// OPTIONS 预检必须返回 2xx 且带上 CORS 头，否则扩展的 POST 根本发不出去。
    /// </summary>
    [Fact]
    public async Task OptionsPreflight_IsAccepted_WithCorsHeaders()
    {
        var collector = new HttpHookCollector(Config());
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/events");
            preflight.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "content-type,x-agentcue-token");

            var response = await http.SendAsync(preflight);

            Assert.True(
                (int)response.StatusCode is >= 200 and < 300,
                $"预检必须成功，实际 {(int)response.StatusCode}");

            var allowOrigin = response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins)
                ? string.Join(",", origins)
                : null;
            Assert.NotNull(allowOrigin);

            var allowHeaders = response.Headers.TryGetValues("Access-Control-Allow-Headers", out var headers)
                ? string.Join(",", headers)
                : null;
            Assert.NotNull(allowHeaders);
            Assert.Contains("X-AgentCue-Token", allowHeaders!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 浏览器扩展的完整字段必须被正确解析：SourceId / ContextKey / Title / Kind /
    /// RoutePayload 里的 tabTitle、tabDomain、windowHint、appHint。
    /// </summary>
    [Fact]
    public async Task BrowserExtensionPayload_IsParsedIntoTaskEvent()
    {
        var collector = new HttpHookCollector(Config());
        AgentTaskEvent? received = null;
        collector.EventProduced += (_, evt) => received = evt;
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var body = """
                {
                  "SourceId": "chatgpt",
                  "ContextKey": "browser-tab:42",
                  "Title": "环境A · ChatGPT",
                  "Subtitle": "网页生成中",
                  "State": "Running",
                  "Kind": "running",
                  "RouteType": "workspace",
                  "RoutePayload": {
                    "workspacePath": "",
                    "windowHint": "ChatGPT - 重构登录页",
                    "sourceId": "chatgpt",
                    "tabTitle": "ChatGPT - 重构登录页",
                    "tabDomain": "chatgpt.com",
                    "appHint": "chrome"
                  }
                }
                """;

            var response = await Post(http, body);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.NotNull(received);
            Assert.Equal("chatgpt", received!.SourceId);
            Assert.Equal("browser-tab:42", received.ContextKey);
            Assert.Equal("环境A · ChatGPT", received.Title);
            Assert.Equal(AgentTaskKind.Running, received.NormalizedKind);
            Assert.True(received.IsRunning);

            Assert.Equal("ChatGPT - 重构登录页", received.RoutePayload["windowHint"]);
            Assert.Equal("ChatGPT - 重构登录页", received.RoutePayload["tabTitle"]);
            Assert.Equal("chatgpt.com", received.RoutePayload["tabDomain"]);
            Assert.Equal("chrome", received.RoutePayload["appHint"]);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 比特浏览器多环境：标题带环境备注时，环境名与网页标题都要保留下来，
    /// 后者用于 Routers 的窗口标题精确置顶。
    /// </summary>
    [Fact]
    public async Task BitBrowserEnvironmentLabel_IsPreservedInTitleAndHint()
    {
        var collector = new HttpHookCollector(Config());
        AgentTaskEvent? received = null;
        collector.EventProduced += (_, evt) => received = evt;
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var body = """
                {
                  "SourceId": "gemini",
                  "ContextKey": "browser-tab:7",
                  "Title": "客户B · Gemini - 财务报表分析",
                  "Subtitle": "网页生成完成",
                  "State": "Completed",
                  "Kind": "completed",
                  "RouteType": "workspace",
                  "RoutePayload": {
                    "windowHint": "Gemini - 财务报表分析",
                    "tabTitle": "Gemini - 财务报表分析",
                    "tabDomain": "gemini.google.com",
                    "appHint": "bitbrowser"
                  }
                }
                """;

            var response = await Post(http, body);

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.NotNull(received);
            Assert.Equal("客户B · Gemini - 财务报表分析", received!.Title);
            // windowHint 必须是纯网页标题（不含环境备注），否则窗口标题匹配会失败。
            Assert.Equal("Gemini - 财务报表分析", received.RoutePayload["windowHint"]);
            Assert.Equal("bitbrowser", received.RoutePayload["appHint"]);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 同标签页 running → completed：两次事件都必须被接收，
    /// 且 <c>ContextKey</c> 一致（引擎据此把 completed 原地翻转，而不是新建一张卡）。
    /// </summary>
    [Fact]
    public async Task SameTabRunningThenCompleted_KeepsSameContextKey()
    {
        var collector = new HttpHookCollector(Config());
        var events = new List<AgentTaskEvent>();
        collector.EventProduced += (_, evt) => events.Add(evt);
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            var running = """
                {
                  "SourceId": "claude",
                  "ContextKey": "browser-tab:99",
                  "Title": "Claude - 代码审查",
                  "State": "Running",
                  "Kind": "running",
                  "RouteType": "workspace",
                  "RoutePayload": { "windowHint": "Claude - 代码审查", "appHint": "chrome" }
                }
                """;

            var completed = """
                {
                  "SourceId": "claude",
                  "ContextKey": "browser-tab:99",
                  "Title": "Claude - 代码审查",
                  "State": "Completed",
                  "Kind": "completed",
                  "RouteType": "workspace",
                  "RoutePayload": { "windowHint": "Claude - 代码审查", "appHint": "chrome" }
                }
                """;

            Assert.Equal(HttpStatusCode.Accepted, (await Post(http, running)).StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, (await Post(http, completed)).StatusCode);

            Assert.Equal(2, events.Count);
            Assert.True(events[0].IsRunning);
            Assert.False(events[1].IsRunning);
            Assert.Equal(events[0].ContextKey, events[1].ContextKey);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FocusWait_ReceivesDispatchedTabIdAndWindowId_AndRejectsUnauthorized()
    {
        var collector = new HttpHookCollector(Config());
        await collector.StartAsync(CancellationToken.None);
        try
        {
            using var http = NewClient(collector.BoundPort);

            // 未授权必须返回 401。
            var unauthorized = new HttpRequestMessage(HttpMethod.Get, "/api/focus-wait?clientId=bit-env-1");
            unauthorized.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
            unauthorized.Headers.TryAddWithoutValidation("X-AgentCue-Token", "wrong-token");
            var denied = await http.SendAsync(unauthorized);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            // 挂起长轮询等待指令。
            var waitReq = new HttpRequestMessage(HttpMethod.Get, "/api/focus-wait?clientId=bit-env-1");
            waitReq.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
            waitReq.Headers.TryAddWithoutValidation("X-AgentCue-Token", Token);
            var waitTask = http.SendAsync(waitReq);

            // 稍等让连接挂上，随后派发精确切标签指令。
            await Task.Delay(50);
            var dispatched = collector.TryDispatchBrowserFocus("bit-env-1", 142, 88);
            Assert.True(dispatched);

            var response = await waitTask;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"tabId\":142", body, StringComparison.Ordinal);
            Assert.Contains("\"windowId\":88", body, StringComparison.Ordinal);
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

    private static async Task<HttpResponseMessage> Post(HttpClient http, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/events")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-AgentCue-Token", Token);
        return await http.SendAsync(request);
    }
}
