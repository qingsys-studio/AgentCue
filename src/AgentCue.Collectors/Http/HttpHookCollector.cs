using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Http;

public sealed class HttpHookCollector : IAgentCollector
{
    public const int MaxBodyBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly int _port;
    private readonly string _authToken;
    private readonly bool _diagnostics;
    private readonly IBrowserPairingPrompt? _pairingPrompt;
    private readonly SemaphoreSlim _state = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>已配对的扩展 Origin。配对成功后记下来，避免重复弹窗。</summary>
    private readonly HashSet<string> _pairedOrigins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 最近一次收到合法扩展请求的时间（UTC ticks）。
    /// 仅用于界面展示"扩展是否已连接"，不参与任何鉴权或路由判断。
    /// 存 ticks 而非 <see cref="DateTimeOffset"/>：后者是结构体，
    /// 不能直接喂给 <see cref="Volatile"/> / <see cref="Interlocked"/> 的泛型重载。
    /// 0 表示从未收到。
    /// </summary>
    private long _lastExtensionActivityTicks;

    /// <summary>
    /// 扩展最近是否活跃过。判定窗口取 10 分钟：
    /// 扩展的 focus 长轮询每 20 秒一轮，正常在线时一定会落进这个窗口；
    /// 超过 10 分钟没有任何请求，基本可以认为用户没装或已停用。
    /// </summary>
    /// <param name="window">判定窗口，默认 10 分钟。测试可传更短的值。</param>
    public bool IsExtensionRecentlyActive(TimeSpan? window = null)
    {
        var span = window ?? TimeSpan.FromMinutes(10);
        var ticks = Interlocked.Read(ref _lastExtensionActivityTicks);
        if (ticks <= 0)
        {
            return false;
        }

        var elapsed = DateTimeOffset.UtcNow - new DateTimeOffset(ticks, TimeSpan.Zero);
        return elapsed <= span;
    }

    /// <summary>记录一次合法扩展活动。只在通过 Origin 与令牌校验后调用。</summary>
    private void TouchExtensionActivity()
    {
        Interlocked.Exchange(ref _lastExtensionActivityTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    private readonly SemaphoreSlim _pairGate = new(1, 1);

    /// <summary>扩展精确切标签页指令：长轮询等待者与短暂重连缓存。</summary>
    private readonly object _focusLock = new();
    private readonly Dictionary<string, TaskCompletionSource<BrowserFocusTarget?>> _focusWaiters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (BrowserFocusTarget Target, DateTimeOffset ExpiresAt)> _pendingFocus = new(StringComparer.Ordinal);

    /// <summary>单次 /api/focus-wait 长轮询挂起上限（秒）。</summary>
    internal TimeSpan FocusWaitTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public readonly record struct BrowserFocusTarget(string ClientId, int TabId, int? WindowId);

    /// <summary>
    /// 向指定浏览器扩展实例派发精确切标签页指令。
    /// 返回 <c>true</c> 表示该扩展当前在线并已即时唤醒；返回 <c>false</c> 表示暂存 4 秒等待其重连。
    /// </summary>
    public bool TryDispatchBrowserFocus(string clientId, int tabId, int? windowId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || tabId < 0)
        {
            return false;
        }

        var key = clientId.Trim();
        var target = new BrowserFocusTarget(key, tabId, windowId);
        TaskCompletionSource<BrowserFocusTarget?>? waiter = null;
        lock (_focusLock)
        {
            if (_focusWaiters.Remove(key, out waiter))
            {
                _pendingFocus.Remove(key);
            }
            else
            {
                _pendingFocus[key] = (target, DateTimeOffset.UtcNow.AddSeconds(4));
            }
        }

        if (waiter is not null)
        {
            var delivered = waiter.TrySetResult(target);
            DiagnosticLog.Write(
                "focus",
                "dispatch=immediate clientId=" + key + " tabId=" + tabId.ToString(CultureInfo.InvariantCulture) + " delivered=" + (delivered ? "1" : "0"),
                _diagnostics);
            return delivered;
        }

        DiagnosticLog.Write(
            "focus",
            "dispatch=queued clientId=" + key + " tabId=" + tabId.ToString(CultureInfo.InvariantCulture),
            _diagnostics);
        return false;
    }

    public HttpHookCollector(RulesConfig config, IBrowserPairingPrompt? pairingPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _port = config.HttpPort;
        _authToken = config.AuthToken ?? string.Empty;
        _diagnostics = config.EnableDiagnosticsLog;
        _pairingPrompt = pairingPrompt;
    }

    public string Id => "http-hook";

    public int BoundPort { get; private set; }

    public event AgentTaskEventHandler? EventProduced;

    public async Task StartAsync(CancellationToken ct)
    {
        await _state.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loop is not null)
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, _port);
            listener.Start();
            _listener = listener;
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _loop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token), CancellationToken.None);
        }
        finally
        {
            _state.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Task? loop;
        await _state.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cts?.Cancel();
            ReleaseAllFocusWaiters();
            _listener?.Stop();
            loop = _loop;
            _loop = null;
            _listener = null;
        }
        finally
        {
            _state.Release();
        }

        if (loop is null)
        {
            return;
        }

        try
        {
            await loop.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, readTimeout.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                HttpResponse response;
                if (request.Method.Equals("GET", StringComparison.Ordinal)
                    && request.Path.Equals("/api/focus-wait", StringComparison.Ordinal))
                {
                    response = await HandleFocusWaitAsync(request, ct).ConfigureAwait(false);
                }
                else
                {
                    response = Handle(request);
                }

                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                await WriteResponseAsync(stream, response, writeTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }
    }

    private HttpResponse Handle(HttpRequest request)
    {
        if (request.Method.Equals("GET", StringComparison.Ordinal) && request.Path.Equals("/health", StringComparison.Ordinal))
        {
            return Json(200, "OK", """{"status":"ok"}""");
        }

        // 只有合法扩展来源才被允许跨域。普通网页（含恶意站点）一律不放行 CORS，
        // 这样即使它拿到回环地址，浏览器也会拦掉响应，读不到任何内容。
        var origin = ReadOrigin(request);
        var extensionOrigin = IsExtensionOrigin(origin) ? origin : null;

        // 浏览器扩展（Manifest V3）从 chrome-extension:// 源发起 POST 时会先发 OPTIONS 预检。
        // 预检本身不携带令牌，因此这里只校验 Origin 是否属于扩展。
        if (request.Method.Equals("OPTIONS", StringComparison.Ordinal))
        {
            return extensionOrigin is null
                ? Json(403, "Forbidden", """{"status":"origin_not_allowed"}""")
                : Json(204, "No Content", "{}", PreflightHeaders(extensionOrigin));
        }

        // 配对端点：仅限扩展 Origin，且必须来自回环地址（监听本就只绑 127.0.0.1）。
        if (request.Method.Equals("POST", StringComparison.Ordinal) && request.Path.Equals("/api/pair", StringComparison.Ordinal))
        {
            return HandlePair(extensionOrigin);
        }

        if (!request.Method.Equals("POST", StringComparison.Ordinal) || !request.Path.Equals("/api/events", StringComparison.Ordinal))
        {
            LogApi(404, null, null, detail: "path=" + request.Path);
            return Json(404, "Not Found", """{"status":"not_found"}""");
        }

        if (!request.Headers.TryGetValue("X-AgentCue-Token", out var token) || !TokenEquals(_authToken, token))
        {
            TryPeekIdentity(request.Body, out var deniedSource, out var deniedTitle);
            LogApi(401, deniedSource, deniedTitle, detail: "bad_token");
            // 401 也必须带 CORS 头：扩展要能读到状态码，才知道该清除失效 Token 并重新配对。
            return Json(401, "Unauthorized", """{"status":"unauthorized"}""", extensionOrigin is null ? null : PreflightHeaders(extensionOrigin));
        }

        if (request.Oversized || request.Body.Length > MaxBodyBytes)
        {
            LogApi(413, null, null, detail: "payload_too_large");
            return Json(413, "Payload Too Large", """{"status":"payload_too_large"}""");
        }

        IncomingEvent? incoming;
        try
        {
            incoming = JsonSerializer.Deserialize<IncomingEvent>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            LogApi(400, null, null, detail: "invalid_json");
            return Json(400, "Bad Request", """{"status":"bad_request"}""");
        }

        if (incoming is null)
        {
            LogApi(400, null, null, detail: "empty_body");
            return Json(400, "Bad Request", """{"status":"bad_request"}""");
        }

        if (!TryCreateEvent(incoming, out var taskEvent, out var error))
        {
            LogApi(400, incoming.SourceId, incoming.Title, detail: "create_failed");
            return Json(400, "Bad Request", error);
        }

        try
        {
            EventProduced?.Invoke(this, taskEvent);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AgentCue] http-hook subscriber failed: {ex}");
        }

        // 令牌与来源都已通过校验，这条请求可以确认扩展在线。
        TouchExtensionActivity();

        LogApi(202, taskEvent.SourceId, taskEvent.Title, taskEvent.NormalizedKind, ReadChannel(incoming));
        return Json(202, "Accepted", """{"status":"accepted"}""", extensionOrigin is null ? null : PreflightHeaders(extensionOrigin));
    }

    /// <summary>
    /// 一键配对：扩展首次接入时请求当前 <c>AuthToken</c>。
    /// <para>
    /// 安全边界（三重）：
    /// <list type="number">
    ///   <item>监听本身只绑 <c>127.0.0.1</c>，外部主机无法连入；</item>
    ///   <item>Origin 必须是 <c>chrome-extension://</c> / <c>extension://</c>，
    ///     普通网页（<c>https://evil.com</c>）即使能发请求也拿不到 Token；</item>
    ///   <item>首次配对必须用户在 AgentCue 上点「允许」，拒绝或超时返回 403。</item>
    /// </list>
    /// 已配对过的扩展直接返回 Token，不重复弹窗。
    /// </para>
    /// </summary>
    private HttpResponse HandlePair(string? extensionOrigin)
    {
        if (extensionOrigin is null)
        {
            return Json(403, "Forbidden", """{"status":"origin_not_allowed"}""");
        }

        if (string.IsNullOrEmpty(_authToken))
        {
            return Json(503, "Service Unavailable", """{"status":"no_token"}""");
        }

        // 已配对：直接下发，不再打扰用户。
        if (IsAlreadyPaired(extensionOrigin))
        {
            return PairSuccess(extensionOrigin);
        }

        // 没有注入确认回调（例如测试或无人值守场景）时，按拒绝处理，绝不静默放行。
        if (_pairingPrompt is null)
        {
            return Json(403, "Forbidden", """{"status":"pairing_unavailable"}""");
        }

        _pairGate.Wait();
        try
        {
            // 双检：并发配对时避免重复弹窗。
            if (IsAlreadyPaired(extensionOrigin))
            {
                return PairSuccess(extensionOrigin);
            }

            var allowed = false;
            try
            {
                // 用户确认框最多等 30 秒，超时按拒绝处理。
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                allowed = _pairingPrompt.ConfirmAsync(extensionOrigin, timeout.Token)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception)
            {
                allowed = false;
            }

            if (!allowed)
            {
                LogPair(extensionOrigin, allowed: false);
                return Json(403, "Forbidden", """{"status":"pairing_denied"}""");
            }

            _pairedOrigins.Add(extensionOrigin);
            // 配对成功即证明扩展已装好并能连通。
            TouchExtensionActivity();
            LogPair(extensionOrigin, allowed: true);
            return PairSuccess(extensionOrigin);
        }
        finally
        {
            _pairGate.Release();
        }
    }

    private bool IsAlreadyPaired(string origin)
    {
        lock (_pairedOrigins)
        {
            return _pairedOrigins.Contains(origin);
        }
    }

    private HttpResponse PairSuccess(string extensionOrigin)
    {
        var body = "{\"status\":\"paired\",\"token\":\"" + JsonEscape(_authToken) + "\"}";
        return Json(200, "OK", body, PreflightHeaders(extensionOrigin));
    }

    private void LogPair(string origin, bool allowed)
    {
        DiagnosticLog.Write(
            "pair",
            "origin=" + origin + " allowed=" + (allowed ? "1" : "0"),
            _diagnostics);
    }

    private static string JsonEscape(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                default:
                    if (ch < 0x20)
                    {
                        builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>读取请求的 <c>Origin</c> 头（缺失返回 <c>null</c>）。</summary>
    private async Task<HttpResponse> HandleFocusWaitAsync(HttpRequest request, CancellationToken ct)
    {
        var origin = ReadOrigin(request);
        var extensionOrigin = IsExtensionOrigin(origin) ? origin : null;
        var cors = extensionOrigin is null ? null : PreflightHeaders(extensionOrigin);

        if (!request.Headers.TryGetValue("X-AgentCue-Token", out var token) || !TokenEquals(_authToken, token))
        {
            return Json(401, "Unauthorized", """{"status":"unauthorized"}""", cors);
        }

        var clientId = ReadQueryParameter(request.RawTarget, "clientId");
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return Json(400, "Bad Request", """{"status":"missing_client_id"}""", cors);
        }

        // 令牌与来源都已通过校验。扩展的 focus 长轮询每 20 秒一轮，
        // 这是"扩展在线"最可靠的信号。
        TouchExtensionActivity();

        var key = clientId.Trim();
        TaskCompletionSource<BrowserFocusTarget?>? waiter = null;
        BrowserFocusTarget? immediate = null;
        TaskCompletionSource<BrowserFocusTarget?>? replaced = null;

        lock (_focusLock)
        {
            if (_pendingFocus.TryGetValue(key, out var pending))
            {
                _pendingFocus.Remove(key);
                if (pending.ExpiresAt >= DateTimeOffset.UtcNow)
                {
                    immediate = pending.Target;
                }
            }

            if (immediate is null)
            {
                if (_focusWaiters.TryGetValue(key, out replaced))
                {
                    _focusWaiters.Remove(key);
                }

                waiter = new TaskCompletionSource<BrowserFocusTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _focusWaiters[key] = waiter;
            }
        }

        replaced?.TrySetResult(null);

        if (immediate is { } hit)
        {
            return FocusTargetResponse(hit, cors);
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(FocusWaitTimeout);
            using var reg = waitCts.Token.Register(() => waiter!.TrySetResult(null));
            var result = await waiter!.Task.ConfigureAwait(false);
            if (result is { } target)
            {
                return FocusTargetResponse(target, cors);
            }

            return Json(200, "OK", """{"status":"idle"}""", cors);
        }
        finally
        {
            lock (_focusLock)
            {
                if (_focusWaiters.TryGetValue(key, out var current) && ReferenceEquals(current, waiter))
                {
                    _focusWaiters.Remove(key);
                }
            }
        }
    }

    private void ReleaseAllFocusWaiters()
    {
        List<TaskCompletionSource<BrowserFocusTarget?>> waiters;
        lock (_focusLock)
        {
            waiters = new List<TaskCompletionSource<BrowserFocusTarget?>>(_focusWaiters.Values);
            _focusWaiters.Clear();
            _pendingFocus.Clear();
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetResult(null);
        }
    }

    private static HttpResponse FocusTargetResponse(BrowserFocusTarget target, Dictionary<string, string>? cors)
    {
        var windowPart = target.WindowId is int wid && wid >= 0
            ? ",\"windowId\":" + wid.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        var body = "{\"tabId\":" + target.TabId.ToString(CultureInfo.InvariantCulture) + windowPart + "}";
        return Json(200, "OK", body, cors);
    }

    private static string? ReadQueryParameter(string rawTarget, string key)
    {
        var queryStart = rawTarget.IndexOf('?');
        if (queryStart < 0 || queryStart + 1 >= rawTarget.Length)
        {
            return null;
        }

        var query = rawTarget[(queryStart + 1)..];
        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            var name = eq >= 0 ? segment[..eq] : segment;
            if (!name.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = eq >= 0 ? segment[(eq + 1)..] : string.Empty;
            return Uri.UnescapeDataString(value);
        }

        return null;
    }

    private static string? ReadOrigin(HttpRequest request)
    {
        return request.Headers.TryGetValue("Origin", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }

    /// <summary>
    /// 是否为浏览器扩展来源。
    /// <para>
    /// Chromium 系为 <c>chrome-extension://</c>；同时接受 <c>extension://</c>
    /// 以兼容部分自定义内核（含比特浏览器环境）。
    /// 注意必须校验完整前缀，<c>https://evil.com/chrome-extension://</c> 这类伪装不算。
    /// </para>
    /// </summary>
    internal static bool IsExtensionOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        var value = origin.Trim();
        return value.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("extension://", StringComparison.OrdinalIgnoreCase);
    }

    private void LogApi(int status, string? sourceId, string? title, string? kind = null, string? channel = null, string? detail = null)
    {
        DiagnosticLog.Write(
            "http",
            "status=" + status.ToString(CultureInfo.InvariantCulture)
            + " SourceId=" + (string.IsNullOrWhiteSpace(sourceId) ? "-" : sourceId)
            + " Title=" + (string.IsNullOrWhiteSpace(title) ? "-" : title)
            + (kind is null ? string.Empty : " kind=" + kind)
            + (channel is null ? string.Empty : " channel=" + channel)
            // 非 2xx 时补一条原因，便于直接定位是鉴权、体积还是报文问题。
            // 注意：绝不打印 Token，也不打印对话正文（Title 已在上游截断）。
            + (detail is null ? string.Empty : " reason=" + detail),
            _diagnostics);
    }

    /// <summary>从载荷的 RoutePayload 里读捕获通道（扩展写入），缺失返回 <c>null</c>。</summary>
    private static string? ReadChannel(IncomingEvent incoming)
    {
        var payload = incoming.RoutePayload;
        if (payload is null)
        {
            return null;
        }

        foreach (var pair in payload)
        {
            if (pair.Key.Equals("channel", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value.Trim();
            }
        }

        return null;
    }

    private static void TryPeekIdentity(byte[] body, out string? sourceId, out string? title)
    {
        sourceId = null;
        title = null;
        if (body.Length == 0)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            sourceId = ReadLooseString(root, "SourceId") ?? ReadLooseString(root, "sourceId");
            title = ReadLooseString(root, "Title") ?? ReadLooseString(root, "title");
        }
        catch (JsonException)
        {
        }
    }

    private static string? ReadLooseString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static bool TryCreateEvent(IncomingEvent incoming, out AgentTaskEvent taskEvent, out string error)
    {
        var eventId = string.IsNullOrWhiteSpace(incoming.EventId) ? Guid.NewGuid().ToString("N") : incoming.EventId.Trim();
        var timestamp = incoming.Timestamp ?? DateTimeOffset.UtcNow;
        var state = incoming.State ?? AgentTaskState.Completed;
        var sourceId = string.IsNullOrWhiteSpace(incoming.SourceId) ? "http" : incoming.SourceId.Trim();
        var contextKey = string.IsNullOrWhiteSpace(incoming.ContextKey) ? eventId : incoming.ContextKey.Trim();
        var title = incoming.Title?.Trim() ?? string.Empty;
        var normalizedKind = AgentTaskKind.Normalize(incoming.Kind);
        if (string.IsNullOrWhiteSpace(title) && AgentTaskKind.IsRunning(normalizedKind))
        {
            var chinese = CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            title = chinese ? "任务执行中" : "Task Running";
        }

        if (AgentTaskKind.IsRunning(normalizedKind) && incoming.State is null)
        {
            state = AgentTaskState.Running;
        }

        var routeType = string.IsNullOrWhiteSpace(incoming.RouteType) ? "workspace" : incoming.RouteType.Trim();
        var payload = incoming.RoutePayload ?? new Dictionary<string, string>();
        taskEvent = new AgentTaskEvent(
            eventId,
            sourceId,
            contextKey,
            title,
            string.IsNullOrWhiteSpace(incoming.Subtitle) ? null : incoming.Subtitle,
            state,
            timestamp,
            routeType,
            new Dictionary<string, string>(payload),
            normalizedKind);
        error = string.Empty;
        return true;
    }

    private static bool TokenEquals(string expected, string actual)
    {
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[2048];
        var headerLength = -1;
        while (headerLength < 0)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
            if (buffer.Length > 16 * 1024)
            {
                return null;
            }

            headerLength = IndexOfHeaderEnd(buffer);
        }

        var raw = buffer.ToArray();
        var headerText = Encoding.UTF8.GetString(raw, 0, headerLength);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0)
            {
                continue;
            }

            var split = lines[i].IndexOf(':');
            if (split <= 0)
            {
                continue;
            }

            headers[lines[i][..split].Trim()] = lines[i][(split + 1)..].Trim();
        }

        var bodyStart = headerLength + 4;
        var already = raw.Length - bodyStart;
        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText)
            && !int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength))
        {
            contentLength = -1;
        }

        if (contentLength < 0)
        {
            return new HttpRequest(parts[0], NormalizePath(parts[1]), parts[1], headers, Array.Empty<byte>());
        }

        if (contentLength > MaxBodyBytes)
        {
            return new HttpRequest(parts[0], NormalizePath(parts[1]), parts[1], headers, Array.Empty<byte>(), Oversized: true);
        }

        var body = new byte[contentLength];
        var copied = 0;
        if (already > 0)
        {
            var take = Math.Min(already, contentLength);
            Buffer.BlockCopy(raw, bodyStart, body, 0, take);
            copied = take;
        }

        while (copied < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            copied += read;
        }

        if (copied != contentLength)
        {
            return null;
        }

        return new HttpRequest(parts[0], NormalizePath(parts[1]), parts[1], headers, body);
    }

    private static int IndexOfHeaderEnd(MemoryStream buffer)
    {
        var length = (int)buffer.Length;
        var data = buffer.GetBuffer();
        for (var i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static string NormalizePath(string raw)
    {
        var path = raw;
        var query = path.IndexOf('?');
        if (query >= 0)
        {
            path = path[..query];
        }

        return path;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, HttpResponse response, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(response.Body);
        var extra = new StringBuilder();
        foreach (var pair in response.Headers)
        {
            extra.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
        }

        var head = $"HTTP/1.1 {response.StatusCode} {response.Reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n{extra}\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static HttpResponse Json(int status, string reason, string body, Dictionary<string, string>? headers = null)
    {
        return new HttpResponse(status, reason, body) { Headers = headers ?? new(StringComparer.OrdinalIgnoreCase) };
    }

    /// <summary>
    /// 浏览器扩展预检响应头：<b>仅回显合法的扩展 Origin</b>。
    /// <para>
    /// 之前的实现是 <c>Access-Control-Allow-Origin: *</c>，等于对任意网页开放回环接口
    /// 的响应读取能力。现在改为只回显 <c>chrome-extension://</c> / <c>extension://</c>，
    /// 普通网页（<c>https://evil.com</c>）拿不到 CORS 授权，浏览器会拦掉响应。
    /// </para>
    /// </summary>
    private static Dictionary<string, string> PreflightHeaders(string extensionOrigin)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Access-Control-Allow-Origin"] = extensionOrigin,
            ["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS",
            ["Access-Control-Allow-Headers"] = "Content-Type, X-AgentCue-Token",
            ["Access-Control-Max-Age"] = "86400",
            ["Vary"] = "Origin"
        };
    }

    private sealed class IncomingEvent
    {
        public string? EventId { get; set; }

        public string? SourceId { get; set; }

        public string? ContextKey { get; set; }

        public string? Title { get; set; }

        public string? Subtitle { get; set; }

        public AgentTaskState? State { get; set; }

        public DateTimeOffset? Timestamp { get; set; }

        public string? RouteType { get; set; }

        public Dictionary<string, string>? RoutePayload { get; set; }

        /// <summary>语义类别（<c>completed</c> / <c>action-required</c>）。缺省或非法值回落为 completed。</summary>
        public string? Kind { get; set; }
    }

    private sealed record HttpRequest(string Method, string Path, string RawTarget, Dictionary<string, string> Headers, byte[] Body, bool Oversized = false);

    private sealed record HttpResponse(int StatusCode, string Reason, string Body)
    {
        /// <summary>额外的响应头（预检用）。普通响应为空，保持既有报文不变。</summary>
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
