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
    private readonly SemaphoreSlim _state = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public HttpHookCollector(RulesConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _port = config.HttpPort;
        _authToken = config.AuthToken ?? string.Empty;
        _diagnostics = config.EnableDiagnosticsLog;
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
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                var response = Handle(request);
                await WriteResponseAsync(stream, response, timeout.Token).ConfigureAwait(false);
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

        if (!request.Method.Equals("POST", StringComparison.Ordinal) || !request.Path.Equals("/api/events", StringComparison.Ordinal))
        {
            return Json(404, "Not Found", """{"status":"not_found"}""");
        }

        if (!request.Headers.TryGetValue("X-AgentCue-Token", out var token) || !TokenEquals(_authToken, token))
        {
            TryPeekIdentity(request.Body, out var deniedSource, out var deniedTitle);
            LogApi(401, deniedSource, deniedTitle);
            return Json(401, "Unauthorized", """{"status":"unauthorized"}""");
        }

        if (request.Oversized || request.Body.Length > MaxBodyBytes)
        {
            return Json(413, "Payload Too Large", """{"status":"payload_too_large"}""");
        }

        IncomingEvent? incoming;
        try
        {
            incoming = JsonSerializer.Deserialize<IncomingEvent>(request.Body, JsonOptions);
        }
        catch (JsonException)
        {
            return Json(400, "Bad Request", """{"status":"bad_request"}""");
        }

        if (incoming is null)
        {
            return Json(400, "Bad Request", """{"status":"bad_request"}""");
        }

        if (!TryCreateEvent(incoming, out var taskEvent, out var error))
        {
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

        LogApi(202, taskEvent.SourceId, taskEvent.Title, taskEvent.NormalizedKind);
        return Json(202, "Accepted", """{"status":"accepted"}""");
    }

    private void LogApi(int status, string? sourceId, string? title, string? kind = null)
    {
        DiagnosticLog.Write(
            "http",
            "status=" + status.ToString(CultureInfo.InvariantCulture)
            + " SourceId=" + (string.IsNullOrWhiteSpace(sourceId) ? "-" : sourceId)
            + " Title=" + (string.IsNullOrWhiteSpace(title) ? "-" : title)
            + (kind is null ? string.Empty : " kind=" + kind),
            _diagnostics);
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
            return new HttpRequest(parts[0], NormalizePath(parts[1]), headers, Array.Empty<byte>());
        }

        if (contentLength > MaxBodyBytes)
        {
            return new HttpRequest(parts[0], NormalizePath(parts[1]), headers, Array.Empty<byte>(), Oversized: true);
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

        return new HttpRequest(parts[0], NormalizePath(parts[1]), headers, body);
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
        var head = $"HTTP/1.1 {response.StatusCode} {response.Reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static HttpResponse Json(int status, string reason, string body)
    {
        return new HttpResponse(status, reason, body);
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

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers, byte[] Body, bool Oversized = false);

    private sealed record HttpResponse(int StatusCode, string Reason, string Body);
}
