using AgentCue.Core.Services;

namespace AgentCue.Core.Tests;

public class FeedbackSanitizerTests
{
    [Fact]
    public void Sanitize_RedactsUserPathsDrivePathsNameTokenAndBearer()
    {
        const string token = "0123456789abcdef0123456789abcdef";
        var input = string.Join(
            ' ',
            @"log C:\Users\alice\AppData\Local\AgentCue\data\diagnostics.log",
            @"build E:\work\AgentCue",
            @"cache D:\temp\agentcue",
            "user alice",
            "auth " + token,
            "Authorization: Bearer " + token,
            "Bearer " + token);

        var sanitized = FeedbackSanitizer.Sanitize(input, currentUserName: "alice", authToken: token);

        Assert.Contains(@"C:\Users\<USER>\", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users\alice", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"E:\work", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"D:\temp", sanitized, StringComparison.Ordinal);
        Assert.Contains("<PATH>", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(token, sanitized, StringComparison.Ordinal);
        Assert.Contains("<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer " + token, sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_RedactsSpacedUserNameEmailAndUrlCredentials()
    {
        var input = string.Join(
            ' ',
            @"C:\Users\John Doe\work",
            "user.name@domain.com",
            "https://user:pass@host/path",
            @"C:\Users\alice is home");

        var sanitized = FeedbackSanitizer.Sanitize(input);

        Assert.Contains(@"C:\Users\<USER>\work", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("John", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("Doe", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("user.name@domain.com", sanitized, StringComparison.Ordinal);
        Assert.Contains("<EMAIL>", sanitized, StringComparison.Ordinal);
        Assert.Contains("https://<REDACTED>@host/path", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass@", sanitized, StringComparison.Ordinal);
        Assert.Contains("is home", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users\alice", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_RedactsSensitiveQueryValues_AndKeepsOtherParameters()
    {
        const string input = "https://api.example.com/v1/run?tab=logs&api_key=sk_test_123";

        var sanitized = FeedbackSanitizer.Sanitize(input);

        Assert.Equal("https://api.example.com/v1/run?tab=logs&api_key=<REDACTED>", sanitized);
    }

    [Fact]
    public void Sanitize_RedactsUrlUserInfoAndTokenQueryTogether()
    {
        const string input = "https://dummy_user:dummy_pass@api.example.com/hook?token=abc123xyz&tab=main";

        var sanitized = FeedbackSanitizer.Sanitize(input);

        Assert.Equal("https://<REDACTED>@api.example.com/hook?token=<REDACTED>&tab=main", sanitized);
        Assert.DoesNotContain("dummy_user", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("dummy_pass", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123xyz", sanitized, StringComparison.Ordinal);
        Assert.Contains("tab=main", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_DoesNotRedactUnrelatedKeysThatShareASuffix()
    {
        var sanitized = FeedbackSanitizer.Sanitize("https://api.example.com/hook?tab=main&monkey=keep&KEY=sekrit");

        Assert.Contains("tab=main", sanitized, StringComparison.Ordinal);
        Assert.Contains("monkey=keep", sanitized, StringComparison.Ordinal);
        Assert.Contains("KEY=<REDACTED>", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("sekrit", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_EmptyInput_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, FeedbackSanitizer.Sanitize(null));
        Assert.Equal(string.Empty, FeedbackSanitizer.Sanitize(string.Empty));
    }
}
