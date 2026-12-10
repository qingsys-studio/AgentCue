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
}
