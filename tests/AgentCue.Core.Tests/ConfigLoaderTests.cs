using System.Text.Json;
using AgentCue.Core.Config;
using AgentCue.Core.Storage;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

public class ConfigLoaderTests
{
    [Fact]
    public void MissingFile_CreatesCompliantRulesWithNonEmptyAuthToken()
    {
        Assert.Equal("config/rules.json", ConfigLoader.DefaultRelativePath);
        Assert.EndsWith(
            Path.Combine("AgentCue", "config", "rules.json"),
            AppPaths.Current.RulesFilePath,
            StringComparison.OrdinalIgnoreCase);

        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        Assert.False(File.Exists(path));

        var loader = new ConfigLoader();
        var created = loader.LoadOrCreate(path);

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
        AssertRules(created);

        var fromDisk = JsonSerializer.Deserialize<RulesConfig>(File.ReadAllText(path));
        Assert.NotNull(fromDisk);
        AssertRules(fromDisk);
        Assert.Equal(created.AuthToken, fromDisk.AuthToken);

        var loadedAgain = loader.LoadOrCreate(path);
        Assert.Equal(created.AuthToken, loadedAgain.AuthToken);

        var second = loader.LoadOrCreate(temp.GetPath("config/rules-other.json"));
        Assert.Matches("^[0-9a-f]{32}$", second.AuthToken);
        Assert.NotEqual(created.AuthToken, second.AuthToken);
    }

    [Fact]
    public void LegacyFile_KeepsToken_AndToleratesRetiredFields()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "HttpPort": 18923,
              "AuthToken": "abc123abc123abc123abc123abc123ab",
              "DebounceMilliseconds": 3000,
              "CdpPorts": [9222, 9223],
              "CdpStartupUrl": "https://example.invalid",
              "SuppressWebWhenFocused": false,
              "CliProcessWhitelist": ["codex"],
              "WebDomainWhitelist": ["chatgpt.com"]
            }
            """);

        var loaded = new ConfigLoader().LoadOrCreate(path);
        Assert.Equal("abc123abc123abc123abc123abc123ab", loaded.AuthToken);
        Assert.Equal(new[] { "gemini", "chatgpt", "openai", "claude", "deepseek", "workbuddy", "cursor", "codex", "kimi", "qwen", "doubao", "perplexity", "poe", "antigravity" }, loaded.NotificationKeywords);
        Assert.True(loaded.EnableDiagnosticsLog);
    }

    [Fact]
    public void DefaultFile_ContainsCurrentFields()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");

        new ConfigLoader().LoadOrCreate(path);

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var fields = document.RootElement.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();

        Assert.Equal(
            ["AuthToken", "BrowserExtensionGuideDismissed", "CheckUpdatesOnStartup", "DebounceMilliseconds", "EnableDiagnosticsLog", "FeedbackEndpoint", "HttpPort", "Language", "NotificationKeywords", "OnboardingCompleted", "SchemaVersion", "UpdateManifestUrl"],
            fields);

        // 已退役的旧键不得再写回文件。
        var raw = File.ReadAllText(path);
        foreach (var retired in new[] { "CliProcessWhitelist", "WebDomainWhitelist", "CdpPorts", "CdpStartupUrl", "SuppressWebWhenFocused" })
        {
            Assert.DoesNotContain(retired, raw, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Language_DefaultsToAuto_AndSurvivesRoundTrip()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");

        var created = new ConfigLoader().LoadOrCreate(path);
        Assert.Equal("auto", created.Language);

        created.Language = "en-US";
        new ConfigLoader().Save(path, created);

        Assert.Equal("en-US", new ConfigLoader().LoadOrCreate(path).Language);
    }

    [Fact]
    public void LegacyFileWithoutLanguage_LoadsAsAuto()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "HttpPort": 18923,
              "AuthToken": "abc123abc123abc123abc123abc123ab"
            }
            """);

        Assert.Equal("auto", new ConfigLoader().LoadOrCreate(path).Language);
    }

    [Fact]
    public void LegacyFile_WithoutSchemaOrOnboarding_UsesDefaults()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = """
            {
              "HttpPort": 18923,
              "AuthToken": "abc123abc123abc123abc123abc123ab",
              "Language": "en-US"
            }
            """;
        File.WriteAllText(path, original);

        var loaded = new ConfigLoader().LoadOrCreate(path);

        Assert.Equal(1, loaded.SchemaVersion);
        Assert.False(loaded.OnboardingCompleted);
        Assert.Equal("en-US", loaded.Language);
        Assert.Equal("abc123abc123abc123abc123abc123ab", loaded.AuthToken);
        // 旧文件本身不被改写，避免一次读取就改掉用户配置。
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void LegacyFile_WithoutUpdateFields_KeepsSafeDefaults()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {
              "HttpPort": 18923,
              "AuthToken": "abc",
              "Language": "zh-CN"
            }
            """);

        var loaded = new ConfigLoader().LoadOrCreate(path);

        Assert.Equal(string.Empty, loaded.FeedbackEndpoint);
        Assert.Equal(string.Empty, loaded.UpdateManifestUrl);
        Assert.True(loaded.CheckUpdatesOnStartup);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.Equal("zh-CN", loaded.Language);
        Assert.Null(loaded.WindowLeft);
        Assert.Null(loaded.WindowTop);
    }

    [Fact]
    public void WindowPosition_RoundTrips_AndLegacyFileOmitsIt()
    {
        using var temp = new TempWorkspace();
        var path = temp.GetPath("config/rules.json");
        var created = new ConfigLoader().LoadOrCreate(path);
        Assert.DoesNotContain("WindowLeft", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Null(created.WindowLeft);
        Assert.Null(created.WindowTop);

        created.WindowLeft = 120.5;
        created.WindowTop = 8;
        new ConfigLoader().Save(path, created);

        var loaded = new ConfigLoader().LoadOrCreate(path);
        Assert.Equal(120.5, loaded.WindowLeft);
        Assert.Equal(8, loaded.WindowTop);

        loaded.WindowLeft = null;
        loaded.WindowTop = null;
        new ConfigLoader().Save(path, loaded);
        var cleared = File.ReadAllText(path);
        Assert.DoesNotContain("WindowLeft", cleared, StringComparison.Ordinal);
        Assert.DoesNotContain("WindowTop", cleared, StringComparison.Ordinal);
        Assert.Null(new ConfigLoader().LoadOrCreate(path).WindowLeft);
    }

    private static void AssertRules(RulesConfig config)
    {
        Assert.Equal(18923, config.HttpPort);
        Assert.Equal(3000, config.DebounceMilliseconds);
        Assert.Matches("^[0-9a-f]{32}$", config.AuthToken);
        Assert.True(config.EnableDiagnosticsLog);
        Assert.Equal("auto", config.Language);
        Assert.Equal(1, config.SchemaVersion);
        Assert.False(config.OnboardingCompleted);
        Assert.Equal(string.Empty, config.FeedbackEndpoint);
        Assert.Equal(string.Empty, config.UpdateManifestUrl);
        Assert.True(config.CheckUpdatesOnStartup);
        Assert.Null(config.WindowLeft);
        Assert.Null(config.WindowTop);
        Assert.Equal(
            new[] { "gemini", "chatgpt", "openai", "claude", "deepseek", "workbuddy", "cursor", "codex", "kimi", "qwen", "doubao", "perplexity", "poe", "antigravity" },
            config.NotificationKeywords);
    }
}
