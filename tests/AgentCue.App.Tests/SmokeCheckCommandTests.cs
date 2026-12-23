using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentCue.App.Services;
using AgentCue.Core.Config;

namespace AgentCue.App.Tests;

public class SmokeCheckCommandTests
{
    [Fact]
    public void CheckCore_PassesWithoutTouchingUserProfile()
    {
        var errors = SmokeCheckCommand.CheckCore();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Theory]
    [InlineData("FeedbackWindow.xaml")]
    [InlineData("CrashReportWindow.xaml")]
    [InlineData("TrialExpiredWindow.xaml")]
    public void WindowXaml_IsWellFormed_AndStaticResourcesAreDeclared(string fileName)
    {
        var document = XDocument.Parse(Read(fileName));
        Assert.Equal("Window", document.Root!.Name.LocalName);

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var declared = document.Descendants()
            .Select(element => element.Attribute(x + "Key")?.Value)
            .Where(key => !string.IsNullOrEmpty(key))
            .Select(key => key!)
            .ToHashSet(StringComparer.Ordinal);
        var referenced = document.Descendants()
            .SelectMany(element => element.Attributes())
            .SelectMany(attribute => Regex.Matches(attribute.Value, @"\{StaticResource\s+([^\s},]+)"))
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        var missing = referenced.Except(declared).ToArray();
        Assert.True(missing.Length == 0, string.Join(", ", missing));
    }

    [Fact]
    public void NewLocalizationKeys_AreSymmetric_AndEnglishHasNoCjk()
    {
        var zh = LocalizationService.KeysFor("zh-CN").ToHashSet(StringComparer.Ordinal);
        var en = LocalizationService.KeysFor("en-US").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(zh.OrderBy(key => key, StringComparer.Ordinal), en.OrderBy(key => key, StringComparer.Ordinal));

        string[] keys =
        [
            "Tray.Feedback",
            "Tray.UpdateAvailable",
            "Tray.TrialActive",
            "Tray.TrialExpired",
            "Feedback.IncludeDiagnostics",
            "Feedback.Preview",
            "Feedback.Submit",
            "Feedback.Copy",
            "Crash.Copy",
            "Crash.OpenFeedback",
            "Trial.ExpiredTitle",
            "Trial.CheckUpdate",
            "Trial.Exit"
        ];

        var chinese = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var english = new LocalizationService("en-US", regionHint: () => "en-US");
        foreach (var key in keys)
        {
            Assert.Contains(key, zh);
            Assert.False(string.IsNullOrWhiteSpace(chinese.Get(key)));
            Assert.False(string.IsNullOrWhiteSpace(english.Get(key)));
            Assert.DoesNotMatch(new Regex(@"[\u4e00-\u9fff]"), english.Get(key));
        }

        Assert.Equal("问题反馈", chinese.Get("Tray.Feedback"));
        Assert.Equal("Feedback", english.Get("Tray.Feedback"));
        Assert.Equal("问题反馈", chinese.Get("Setup.Feedback"));
        Assert.Equal("Feedback", english.Get("Setup.Feedback"));
        Assert.Equal("试用已到期", chinese.Get("Tray.TrialExpired"));
        Assert.Equal("Trial Expired", english.Get("Tray.TrialExpired"));
    }

    [Fact]
    public void CheckJson_WindowPlacementRoundtrip_AndTitleFallbackStayInPayload()
    {
        var errors = new List<string>();
        var defaults = JsonSerializer.Serialize(new RulesConfig { WindowLeft = null, WindowTop = null });
        SmokeCheckCommand.CheckWindowPlacementRoundtrip(defaults, errors);
        SmokeCheckCommand.CheckTitleFallbackMarker(errors);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    private static string Read(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AgentCue.App", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(fileName);
    }
}
