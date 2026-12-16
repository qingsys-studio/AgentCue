using System.IO;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class CrashReportServiceTests
{
    [Fact]
    public void TryWrite_StoresSanitizedReportInSandbox()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string token = "abcdef0123456789abcdef0123456789";
            var exception = new InvalidOperationException(@"boom C:\Users\alice\AppData\secret " + token);
            var when = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

            var report = CrashReportService.TryWrite(
                exception,
                root,
                when,
                version: "0.0.1",
                osVersion: "Windows",
                currentUserName: "alice",
                authToken: token);

            var path = Path.Combine(root, "crash-20260304-050607.log");
            Assert.True(File.Exists(path));
            var stored = File.ReadAllText(path);
            Assert.Equal(report, stored);
            Assert.Contains("InvalidOperationException", stored, StringComparison.Ordinal);
            Assert.Contains("0.0.1", stored, StringComparison.Ordinal);
            Assert.Contains(@"C:\Users\<USER>", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(@"C:\Users\alice", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("alice", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(token, stored, StringComparison.Ordinal);
            Assert.Contains("<REDACTED>", stored, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryWrite_StripsUrlUserInfoAndQueryToken()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "crash-url-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string secretUrl = "https://dummy_user:dummy_pass@api.example.com/hook?token=abc123xyz&tab=main";
            var report = CrashReportService.TryWrite(
                new InvalidOperationException(secretUrl),
                root,
                new DateTimeOffset(2026, 12, 14, 8, 56, 38, TimeSpan.Zero),
                version: "0.0.1",
                osVersion: "Windows");

            Assert.NotNull(report);
            Assert.Contains("tab=main", report, StringComparison.Ordinal);
            Assert.Contains("token=<REDACTED>", report, StringComparison.Ordinal);
            Assert.DoesNotContain("dummy_user", report, StringComparison.Ordinal);
            Assert.DoesNotContain("dummy_pass", report, StringComparison.Ordinal);
            Assert.DoesNotContain("abc123xyz", report, StringComparison.Ordinal);

            var stored = File.ReadAllText(Directory.GetFiles(root).Single());
            Assert.Equal(report, stored);
            Assert.DoesNotContain("dummy_user", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("dummy_pass", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("abc123xyz", stored, StringComparison.Ordinal);
            Assert.Contains("tab=main", stored, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
