using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentCue.Core.Services;

namespace AgentCue.App.Services;

/// <summary>台账统一反馈契约。appId 固定为 <c>agentcue</c>。</summary>
public sealed class FeedbackPayload
{
    public const string FixedAppId = "agentcue";

    public const int MaxContentLength = 2000;

    [JsonPropertyName("appId")]
    public string AppId { get; set; } = FixedAppId;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; set; } = string.Empty;

    [JsonPropertyName("osVersion")]
    public string OsVersion { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = "bug";

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("contact")]
    public string? Contact { get; set; }

    [JsonPropertyName("diagnosticSummary")]
    public string? DiagnosticSummary { get; set; }
}

public sealed record FeedbackSubmitResult(bool Succeeded, string? Reason, int? StatusCode);

/// <summary>
/// 把脱敏后的反馈提交到 <see cref="FeedbackPayload"/> 约定的接口。
/// 地址为空或网络失败时返回失败结果，不抛未捕获异常。
/// </summary>
public sealed class FeedbackClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly HashSet<string> Categories = new(StringComparer.Ordinal)
    {
        "bug",
        "feature",
        "ux"
    };

    private readonly string _endpoint;
    private readonly HttpMessageHandler _handler;
    private readonly bool _ownsHandler;

    public FeedbackClient(string? endpoint, HttpMessageHandler? handler = null)
    {
        _endpoint = endpoint?.Trim() ?? string.Empty;
        _ownsHandler = handler is null;
        _handler = handler ?? new HttpClientHandler();
    }

    /// <summary>生成供预览和复制的脱敏文本。不会发起网络请求。</summary>
    public static string BuildSanitizedText(
        FeedbackPayload payload,
        string? currentUserName = null,
        string? authToken = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var sanitized = SanitizePayload(payload, currentUserName, authToken);
        var builder = new StringBuilder();
        builder.Append("appId: ").AppendLine(sanitized.AppId);
        builder.Append("appVersion: ").AppendLine(sanitized.AppVersion);
        builder.Append("osVersion: ").AppendLine(sanitized.OsVersion);
        builder.Append("category: ").AppendLine(sanitized.Category);
        builder.Append("contact: ").AppendLine(sanitized.Contact ?? string.Empty);
        builder.AppendLine("content:");
        builder.AppendLine(sanitized.Content);
        if (!string.IsNullOrWhiteSpace(sanitized.DiagnosticSummary))
        {
            builder.AppendLine("diagnosticSummary:");
            builder.AppendLine(sanitized.DiagnosticSummary);
        }

        return builder.ToString();
    }

    public async Task<FeedbackSubmitResult> SubmitAsync(
        FeedbackPayload payload,
        string? currentUserName = null,
        string? authToken = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(payload);
            if (string.IsNullOrWhiteSpace(_endpoint))
            {
                return new FeedbackSubmitResult(false, "endpoint-not-configured", null);
            }

            if (!Categories.Contains(payload.Category))
            {
                return new FeedbackSubmitResult(false, "invalid-category", null);
            }

            var sanitized = SanitizePayload(payload, currentUserName, authToken);
            var json = JsonSerializer.Serialize(sanitized, JsonOptions);
            using var client = new HttpClient(_handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(_endpoint, content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                return new FeedbackSubmitResult(false, "http-" + code.ToString(CultureInfo.InvariantCulture), code);
            }

            return new FeedbackSubmitResult(true, null, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new FeedbackSubmitResult(false, ex.GetType().Name, null);
        }
    }

    public void Dispose()
    {
        if (_ownsHandler)
        {
            _handler.Dispose();
        }
    }

    private static FeedbackPayload SanitizePayload(FeedbackPayload payload, string? currentUserName, string? authToken)
    {
        var content = payload.Content ?? string.Empty;
        if (content.Length > FeedbackPayload.MaxContentLength)
        {
            content = content[..FeedbackPayload.MaxContentLength];
        }

        return new FeedbackPayload
        {
            AppId = FeedbackPayload.FixedAppId,
            AppVersion = FeedbackSanitizer.Sanitize(payload.AppVersion, currentUserName, authToken),
            OsVersion = FeedbackSanitizer.Sanitize(payload.OsVersion, currentUserName, authToken),
            Category = payload.Category,
            Content = FeedbackSanitizer.Sanitize(content, currentUserName, authToken),
            Contact = string.IsNullOrWhiteSpace(payload.Contact)
                ? null
                : FeedbackSanitizer.Sanitize(payload.Contact, currentUserName, authToken, redactEmails: false),
            DiagnosticSummary = string.IsNullOrWhiteSpace(payload.DiagnosticSummary)
                ? null
                : FeedbackSanitizer.Sanitize(payload.DiagnosticSummary, currentUserName, authToken)
        };
    }
}
