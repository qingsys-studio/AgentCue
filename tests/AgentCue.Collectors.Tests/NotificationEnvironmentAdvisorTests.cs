using AgentCue.Collectors.Diagnostics;

namespace AgentCue.Collectors.Tests;

public sealed class NotificationEnvironmentAdvisorTests
{
    /// <summary>真实 Chrome <c>Preferences</c> 中 notifications 例外的原始结构（pattern → setting）。</summary>
    private const string ChromePreferences = """
        {
          "profile": {
            "content_settings": {
              "exceptions": {
                "notifications": {
                  "https://gemini.google.com:443,*": {
                    "setting": 1,
                    "last_modified": "13441033411220235"
                  },
                  "https://mail.google.com:443,*": {
                    "setting": 1
                  },
                  "https://chatgpt.com:443,*": {
                    "setting": 2
                  }
                }
              }
            }
          }
        }
        """;

    private static readonly string[] AiDomains =
    [
        "gemini.google.com",
        "chatgpt.com",
        "claude.ai",
        "chat.deepseek.com"
    ];

    [Fact]
    public void Analyze_RealChromeStructure_IdentifiesAllowedAndBlockedSites()
    {
        var analysis = NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(ChromePreferences, AiDomains);

        Assert.Equal(4, analysis.Sites.Count);
        Assert.Equal(["gemini.google.com"], analysis.AllowedDomains);
        Assert.Equal(["chatgpt.com"], analysis.BlockedDomains);
        Assert.Equal(["chatgpt.com", "claude.ai", "chat.deepseek.com"], analysis.MissingDomains);
        Assert.True(analysis.HasAnyAllowed);
        Assert.Equal(1, analysis.AllowedCount);

        var gemini = analysis.Sites.Single(site => site.Domain == "gemini.google.com");
        Assert.Equal(1, gemini.Setting);
        Assert.True(gemini.IsAllowed);

        var chatgpt = analysis.Sites.Single(site => site.Domain == "chatgpt.com");
        Assert.Equal(2, chatgpt.Setting);
        Assert.True(chatgpt.IsBlocked);

        var claude = analysis.Sites.Single(site => site.Domain == "claude.ai");
        Assert.True(claude.IsUnset);
        Assert.Null(claude.Setting);
    }

    [Fact]
    public void Analyze_MissingDomainEntries_AreReportedAsUnset()
    {
        const string json = """
            { "profile": { "content_settings": { "exceptions": { "notifications": {} } } } }
            """;

        var analysis = NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(json, AiDomains);

        Assert.Equal(4, analysis.Sites.Count);
        Assert.All(analysis.Sites, site => Assert.True(site.IsUnset));
        Assert.Empty(analysis.AllowedDomains);
        Assert.False(analysis.HasAnyAllowed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ this is not json")]
    [InlineData("{\"profile\": ")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"profile\": {\"content_settings\": {\"exceptions\": {\"notifications\": []}}}}")]
    public void Analyze_CorruptOrUnexpectedJson_ReturnsEmptyWithoutThrowing(string json)
    {
        var analysis = NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(json, AiDomains);

        Assert.Empty(analysis.AllowedDomains);
        Assert.False(analysis.HasAnyAllowed);
        Assert.Equal(0, analysis.AllowedCount);
    }

    [Fact]
    public void Analyze_NullJsonAndNullDomains_AreSafe()
    {
        Assert.Empty(NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(null, AiDomains).Sites);
        Assert.Empty(NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(ChromePreferences, null!).Sites);
        Assert.Empty(NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson("{}", []).Sites);
    }

    [Fact]
    public void Analyze_TrailingCommasAndComments_AreTolerated()
    {
        const string json = """
            {
              // Chrome 允许 Preferences 里出现注释式残留（容错解析）
              "profile": {
                "content_settings": {
                  "exceptions": {
                    "notifications": {
                      "https://claude.ai:443,*": { "setting": 1, },
                    },
                  },
                },
              },
            }
            """;

        var analysis = NotificationEnvironmentAdvisor.AnalyzeBrowserPreferencesJson(json, AiDomains);

        Assert.Equal(["claude.ai"], analysis.AllowedDomains);
    }

    [Theory]
    [InlineData("https://gemini.google.com:443,*", "gemini.google.com")]
    [InlineData("https://chatgpt.com,*", "chatgpt.com")]
    [InlineData("https://claude.ai:443", "claude.ai")]
    [InlineData("[*.]google.com,*", "google.com")]
    [InlineData("*.deepseek.com", "deepseek.com")]
    [InlineData("chat.deepseek.com", "chat.deepseek.com")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ExtractHost_NormalizesChromePatterns(string? pattern, string expected)
    {
        Assert.Equal(expected, NotificationEnvironmentAdvisor.ExtractHost(pattern));
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData(" 0 ", false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("garbage", null)]
    [InlineData("7", null)]
    public void ParseToggle_InterpretsRegistryValues(string? raw, bool? expected)
    {
        Assert.Equal(expected, NotificationEnvironmentAdvisor.ParseToggle(raw));
    }

    [Fact]
    public void Check_SystemToggleOff_RequiresGuidance()
    {
        var advisor = CreateAdvisor(
            registry: (key, name) =>
                name == NotificationEnvironmentAdvisor.ToastEnabledValueName && key == NotificationEnvironmentAdvisor.PushNotificationsKey
                    ? "0"
                    : null,
            preferencesJson: ChromePreferences);

        var report = advisor.Check(["cursor:ok"]);

        Assert.True(report.SystemToastDisabled);
        Assert.True(report.NeedsGuidance);
        Assert.Contains("toast=off", report.ToSummary(), StringComparison.Ordinal);
    }

    [Fact]
    public void Check_BrowserAuthorizedAndHookEnabled_NeedsNoGuidance()
    {
        var advisor = CreateAdvisor(registry: (_, _) => null, preferencesJson: ChromePreferences);

        var report = advisor.Check(["cursor:ok"]);

        Assert.False(report.SystemToastDisabled);
        Assert.False(report.NeedsGuidance);
        Assert.Contains("needsGuidance=no", report.ToSummary(), StringComparison.Ordinal);
    }

    [Fact]
    public void Check_NoBrowserAuthorizationAndNoHooks_RequiresGuidance()
    {
        var advisor = CreateAdvisor(registry: (_, _) => null, preferencesJson: null);

        var report = advisor.Check(["cursor:skipped", "claude:skipped", "codex:skipped"]);

        Assert.Empty(report.Browsers.SelectMany(browser => browser.Analysis.AllowedDomains));
        Assert.False(report.AnyHookEnabled);
        Assert.True(report.NeedsGuidance);
        Assert.Contains("needsGuidance=yes", report.ToSummary(), StringComparison.Ordinal);
    }

    [Fact]
    public void Check_HookOnlyWithoutBrowserAuthorization_NeedsNoGuidance()
    {
        var advisor = CreateAdvisor(registry: (_, _) => null, preferencesJson: null);

        var report = advisor.Check(["cursor:ok", "claude:skipped", "codex:skipped"]);

        Assert.False(report.AnyBrowserAuthorizedAiSite);
        Assert.True(report.AnyHookEnabled);
        Assert.False(report.NeedsGuidance);
    }

    [Fact]
    public void Check_BrowserAuthorizationWithoutHooks_NeedsNoGuidance()
    {
        var advisor = CreateAdvisor(registry: (_, _) => null, preferencesJson: ChromePreferences);

        var report = advisor.Check([]);

        Assert.True(report.AnyBrowserAuthorizedAiSite);
        Assert.False(report.AnyHookEnabled);
        Assert.False(report.NeedsGuidance);
    }

    [Fact]
    public void Check_PerAppMute_IsReportedButDoesNotForceGuidance()
    {
        var advisor = CreateAdvisor(
            registry: (key, name) =>
                name == NotificationEnvironmentAdvisor.EnabledValueName
                && key.EndsWith(NotificationEnvironmentAdvisor.ChromeAppId, StringComparison.Ordinal)
                    ? "0"
                    : null,
            preferencesJson: ChromePreferences);

        var report = advisor.Check(["cursor:ok"]);

        Assert.True(report.ChromeApp.IsMuted);
        Assert.False(report.EdgeApp.IsMuted);
        Assert.False(report.NeedsGuidance);
    }

    [Fact]
    public void Check_ThrowingProbes_AreSwallowedAndDegradeGracefully()
    {
        var advisor = new NotificationEnvironmentAdvisor(
            registryReader: (_, _) => throw new UnauthorizedAccessException("denied"),
            fileReader: _ => throw new IOException("locked"),
            directoryExists: _ => true,
            fileExists: _ => true);

        var report = advisor.Check(["cursor:ok"]);

        Assert.Null(report.SystemToastEnabled);
        Assert.False(report.SystemToastDisabled);
        Assert.All(report.Browsers, browser => Assert.False(browser.PreferencesFound));
        Assert.False(report.NeedsGuidance);
    }

    [Fact]
    public void Check_ReportsInstalledBrowsersWithoutPreferences()
    {
        var advisor = new NotificationEnvironmentAdvisor(
            registryReader: (_, _) => null,
            fileReader: _ => null,
            directoryExists: _ => true,
            fileExists: _ => false);

        var report = advisor.Check([]);

        Assert.Equal(2, report.Browsers.Count);
        Assert.All(report.Browsers, browser =>
        {
            Assert.True(browser.Installed);
            Assert.False(browser.PreferencesFound);
            Assert.Empty(browser.Analysis.AllowedDomains);
        });
        Assert.True(report.NeedsGuidance);
    }

    [Fact]
    public void DefaultAiDomains_CoverMainstreamWebClients()
    {
        Assert.Equal(
            ["gemini.google.com", "chatgpt.com", "claude.ai", "chat.deepseek.com"],
            NotificationEnvironmentAdvisor.DefaultAiDomains);
    }

    [Fact]
    public void DefaultPaths_AreDerivedFromEnvironmentVariablesOnly()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.False(string.IsNullOrWhiteSpace(localAppData));

        // 路径必须完全由 LocalApplicationData 拼接得出，不含任何硬编码的盘符或用户名。
        Assert.Equal(
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Preferences"),
            NotificationEnvironmentAdvisor.ChromePreferencesPath);
        Assert.Equal(
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Preferences"),
            NotificationEnvironmentAdvisor.EdgePreferencesPath);

        Assert.StartsWith(localAppData, NotificationEnvironmentAdvisor.ChromeUserDataRoot, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(localAppData, NotificationEnvironmentAdvisor.EdgeUserDataRoot, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("Preferences", NotificationEnvironmentAdvisor.ChromePreferencesPath, StringComparison.Ordinal);
    }

    [Fact]
    public void HookStatusSummary_ReadsIntegratorResults()
    {
        var summary = new HookStatusSummary(["cursor:ok", "claude:ok", "codex:skipped"]);

        Assert.True(summary.CursorEnabled);
        Assert.True(summary.ClaudeEnabled);
        Assert.False(summary.CodexEnabled);
        Assert.False(summary.OpenCodeEnabled);
        Assert.True(summary.AnyEnabled);
        Assert.Equal(2, summary.EnabledCount);
        Assert.False(HookStatusSummary.Empty.AnyEnabled);
    }

    [Fact]
    public void HookStatusSummary_TracksOpenCodeState()
    {
        var summary = new HookStatusSummary(["opencode:ok"]);

        Assert.True(summary.OpenCodeEnabled);
        Assert.True(summary.AnyEnabled);
        Assert.Equal(1, summary.EnabledCount);
        Assert.False(summary.CursorEnabled);

        // 未安装应视为"未启用"，不能误当成已挂载。
        var notFound = new HookStatusSummary(["opencode:not-found"]);
        Assert.False(notFound.OpenCodeEnabled);
        Assert.False(notFound.AnyEnabled);
        Assert.Equal(0, notFound.EnabledCount);
    }

    [Fact]
    public void HookStatusSummary_CountsAllFourHooks()
    {
        var summary = new HookStatusSummary(["cursor:ok", "claude:ok", "codex:ok", "opencode:ok"]);

        Assert.Equal(4, summary.EnabledCount);
        Assert.Equal(["cursor", "claude", "codex", "opencode"], HookStatusSummary.KnownHooks);
    }

    private static NotificationEnvironmentAdvisor CreateAdvisor(
        Func<string, string?, string?> registry,
        string? preferencesJson)
    {
        return new NotificationEnvironmentAdvisor(
            registryReader: registry,
            fileReader: _ => preferencesJson,
            directoryExists: _ => true,
            fileExists: _ => preferencesJson is not null);
    }
}
