using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentCue.Core.Services;

/// <summary>静态 <c>latest.json</c> 清单。字段名与线上契约一致，混淆时整型跳过。</summary>
public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("minRequiredVersion")]
    public string MinRequiredVersion { get; set; } = string.Empty;

    [JsonPropertyName("changelogZh")]
    public string ChangelogZh { get; set; } = string.Empty;

    [JsonPropertyName("changelogEn")]
    public string ChangelogEn { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>一次更新检查的结果。网络失败时 <see cref="Error"/> 有值且不抛异常。</summary>
public sealed record UpdateCheckResult(UpdateManifest? Manifest, DateTimeOffset? ServerDate, string? Error)
{
    public bool Succeeded => Manifest is not null && string.IsNullOrEmpty(Error);
}

/// <summary>
/// 静默更新检查：拉取清单、比较三段版本、校验 SHA-256，并读出响应头 <c>Date</c> 供试用校时。
/// </summary>
public sealed class UpdateCheckService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly HttpMessageHandler _handler;
    private readonly bool _ownsHandler;

    public UpdateCheckService(HttpMessageHandler? handler = null)
    {
        _ownsHandler = handler is null;
        _handler = handler ?? new HttpClientHandler();
    }

    /// <summary>
    /// <paramref name="latestVersion"/> 是否严格新于 <paramref name="currentVersion"/>。
    /// 只比较前三段数字，<c>0.0.1</c> &lt; <c>0.1.0</c> &lt; <c>1.0.0</c>。无法解析时返回 <c>false</c>。
    /// </summary>
    public static bool IsNewerVersion(string? currentVersion, string? latestVersion)
    {
        if (!TryParse(latestVersion, out var latest) || !TryParse(currentVersion, out var current))
        {
            return false;
        }

        var compared = Compare(latest, current);
        return compared > 0;
    }

    /// <summary>计算 <paramref name="data"/> 剩余内容的 SHA-256，与十六进制摘要比较（忽略大小写）。</summary>
    public static bool VerifySha256(Stream data, string? expectedHex)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (string.IsNullOrWhiteSpace(expectedHex))
        {
            return false;
        }

        var expected = expectedHex.Trim();
        if (expected.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            expected = expected[2..];
        }

        if (expected.Length == 0)
        {
            return false;
        }

        var actual = Convert.ToHexString(SHA256.HashData(data));
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>请求清单。地址为空、HTTP 失败或 JSON 无法解析时返回失败结果，不抛异常。</summary>
    public async Task<UpdateCheckResult> CheckAsync(string? manifestUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            return new UpdateCheckResult(null, null, "manifest-url-empty");
        }

        try
        {
            using var client = new HttpClient(_handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            using var response = await client.GetAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
            var serverDate = response.Headers.Date;
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(null, serverDate, "http-" + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                return new UpdateCheckResult(null, serverDate, "manifest-invalid");
            }

            return new UpdateCheckResult(manifest, serverDate, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(null, null, ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (_ownsHandler)
        {
            _handler.Dispose();
        }
    }

    private static bool TryParse(string? text, out (int Major, int Minor, int Patch) version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var core = text.Trim();
        var suffix = core.IndexOfAny(['-', '+']);
        if (suffix >= 0)
        {
            core = core[..suffix];
        }

        var parts = core.Split('.');
        if (parts.Length < 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = (major, minor, patch);
        return true;
    }

    private static int Compare((int Major, int Minor, int Patch) left, (int Major, int Minor, int Patch) right)
    {
        var major = left.Major.CompareTo(right.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = left.Minor.CompareTo(right.Minor);
        return minor != 0 ? minor : left.Patch.CompareTo(right.Patch);
    }
}
