using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentCue.Core.Services;

namespace AgentCue.Core.Tests;

public class UpdateCheckServiceTests
{
    [Fact]
    public void IsNewerVersion_OrdersThreePartSemVer()
    {
        Assert.True(UpdateCheckService.IsNewerVersion("0.0.1", "0.1.0"));
        Assert.True(UpdateCheckService.IsNewerVersion("0.1.0", "1.0.0"));
        Assert.True(UpdateCheckService.IsNewerVersion("0.0.1.0", "0.1.0"));
        Assert.False(UpdateCheckService.IsNewerVersion("1.0.0", "0.1.0"));
        Assert.False(UpdateCheckService.IsNewerVersion("0.0.1", "0.0.1"));
        Assert.False(UpdateCheckService.IsNewerVersion("not-a-version", "1.0.0"));
    }

    [Fact]
    public void VerifySha256_AcceptsMatchingDigest_AndRejectsTampering()
    {
        var bytes = Encoding.UTF8.GetBytes("agentcue-1b");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        using var good = new MemoryStream(bytes);
        Assert.True(UpdateCheckService.VerifySha256(good, digest));

        var tampered = bytes.ToArray();
        tampered[0] ^= 0xFF;
        using var bad = new MemoryStream(tampered);
        Assert.False(UpdateCheckService.VerifySha256(bad, digest));
    }

    [Fact]
    public async Task CheckAsync_ParsesManifest_AndReadsDateHeader()
    {
        var serverDate = new DateTimeOffset(2026, 6, 1, 3, 4, 5, TimeSpan.Zero);
        var manifest = new UpdateManifest
        {
            Version = "0.1.0",
            MinRequiredVersion = "0.0.1",
            ChangelogZh = "修复",
            ChangelogEn = "Fixes",
            DownloadUrl = "https://example.test/AgentCue-Setup.exe",
            Sha256 = "abc"
        };
        var json = JsonSerializer.Serialize(manifest);
        using var service = new UpdateCheckService(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            response.Headers.Date = serverDate;
            return response;
        }));

        var result = await service.CheckAsync("https://example.test/latest.json");

        Assert.True(result.Succeeded);
        Assert.Equal(serverDate, result.ServerDate);
        Assert.Equal("0.1.0", result.Manifest!.Version);
        Assert.Equal("0.0.1", result.Manifest.MinRequiredVersion);
        Assert.Equal("修复", result.Manifest.ChangelogZh);
        Assert.Equal("Fixes", result.Manifest.ChangelogEn);
        Assert.Equal("https://example.test/AgentCue-Setup.exe", result.Manifest.DownloadUrl);
        Assert.Equal("abc", result.Manifest.Sha256);
    }

    [Fact]
    public async Task CheckAsync_EmptyUrlOrHttpFailure_DoesNotThrow()
    {
        using var service = new UpdateCheckService(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var empty = await service.CheckAsync("  ");
        Assert.False(empty.Succeeded);
        Assert.Equal("manifest-url-empty", empty.Error);

        var failed = await service.CheckAsync("https://example.test/latest.json");
        Assert.False(failed.Succeeded);
        Assert.Equal("http-500", failed.Error);
        Assert.Null(failed.Manifest);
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
