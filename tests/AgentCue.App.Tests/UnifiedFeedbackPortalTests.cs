using System.IO;
using System.Reflection;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class UnifiedFeedbackPortalTests
{
    [Theory]
    [InlineData("0.0.16+a5ce343db1715b77b5071d1d7bcd77b52147a1a5", "0.0.16")]
    [InlineData("1.2.3+gitHash", "1.2.3")]
    [InlineData("  0.0.16+abc  ", "0.0.16")]
    [InlineData("0.0.16", "0.0.16")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeVersion_StripsGitHashMetadata(string? raw, string expected)
    {
        Assert.Equal(expected, UnifiedFeedbackPortal.NormalizeVersion(raw));
    }

    [Fact]
    public void ReadProductVersion_UsesInformationalVersionWithoutGitHash()
    {
        var version = UnifiedFeedbackPortal.ReadProductVersion(typeof(UnifiedFeedbackPortal).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain("+", version, StringComparison.Ordinal);

        var informational = typeof(UnifiedFeedbackPortal).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            Assert.Equal(UnifiedFeedbackPortal.NormalizeVersion(informational), version);
        }
    }

    [Fact]
    public void BuildUrl_IncludesProductVersionPlatformAndLang()
    {
        var url = UnifiedFeedbackPortal.BuildUrl("0.0.16+deadbeef", "zh");
        Assert.Equal(
            "https://feedback.qingsys.com/?product=agentcue&version=0.0.16&platform=windows&lang=zh",
            url);
    }

    [Fact]
    public void ResolveLang_FollowsUiLanguage()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");
        Assert.Equal("zh", UnifiedFeedbackPortal.ResolveLang(zh));
        Assert.Equal("en", UnifiedFeedbackPortal.ResolveLang(en));
        Assert.Contains("lang=en", UnifiedFeedbackPortal.BuildUrl("1.0.0", UnifiedFeedbackPortal.ResolveLang(en)), StringComparison.Ordinal);
    }

    [Fact]
    public void SetupGuideXaml_ContainsFeedbackEntry()
    {
        var setup = ReadSetupXaml();
        Assert.Contains("FeedbackLink", setup, StringComparison.Ordinal);
        Assert.Contains("OnFeedbackClick", setup, StringComparison.Ordinal);
    }

    private static string ReadSetupXaml()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AgentCue.App", "Views", "SetupGuideWindow.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("SetupGuideWindow.xaml");
    }
}
