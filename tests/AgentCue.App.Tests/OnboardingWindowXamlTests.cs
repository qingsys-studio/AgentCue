using System.IO;
using System.Xml.Linq;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class OnboardingWindowXamlTests
{
    [Fact]
    public void OnboardingWindowXaml_IsWellFormed_AndStaticResourcesAreDeclared()
    {
        var document = XDocument.Parse(Read("OnboardingWindow.xaml"));
        Assert.Equal("Window", document.Root!.Name.LocalName);

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var declared = document.Descendants()
            .Select(element => element.Attribute(x + "Key")?.Value)
            .Where(key => !string.IsNullOrEmpty(key))
            .Select(key => key!)
            .ToHashSet(StringComparer.Ordinal);

        var referenced = document.Descendants()
            .SelectMany(element => element.Attributes())
            .SelectMany(attribute => System.Text.RegularExpressions.Regex.Matches(
                attribute.Value,
                @"\{StaticResource\s+([^\s},]+)"))
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        var missing = referenced.Except(declared).ToArray();
        Assert.True(missing.Length == 0, string.Join(", ", missing));
    }

    [Fact]
    public void OnboardingAndSetupGuide_ShowHighContrastCapabilityNotice()
    {
        var onboarding = Read("OnboardingWindow.xaml");
        var setup = Read(Path.Combine("Views", "SetupGuideWindow.xaml"));

        foreach (var xaml in new[] { onboarding, setup })
        {
            Assert.Contains("#33FF9F1C", xaml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#FFFF9F1C", xaml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#FFFFD166", xaml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("FontWeight=\"SemiBold\"", xaml, StringComparison.Ordinal);
        }

        Assert.Contains("CapabilityNotice", onboarding, StringComparison.Ordinal);
        Assert.Contains("Width=\"3\"", onboarding, StringComparison.Ordinal);

        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");
        Assert.Equal(
            "Claude Code、Cursor、OpenCode、Antigravity 支持实时显示「运行中」状态；WorkBuddy、Codex 及 Chrome / Edge 网页端 AI（Gemini / ChatGPT / Claude / DeepSeek）受限于原软件机制，暂不支持捕获「运行中」状态，仅在任务完成或等待确认时提醒上岛。",
            zh.Get("Onboarding.CapabilityNotice"));
        Assert.Equal(
            "Claude Code, Cursor, OpenCode, and Antigravity support real-time Running tracking. Due to upstream platform limitations, WorkBuddy, Codex, and Chrome/Edge Web AI (Gemini / ChatGPT / Claude / DeepSeek) do not report Running status and will notify you only when Completed or Action Required.",
            en.Get("Onboarding.CapabilityNotice"));

        var zhKeys = LocalizationService.KeysFor("zh-CN").ToHashSet(StringComparer.Ordinal);
        var enKeys = LocalizationService.KeysFor("en-US").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(zhKeys.OrderBy(key => key, StringComparer.Ordinal), enKeys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Contains("Emit.RunningTitle", zhKeys);
        Assert.Contains("Onboarding.SendDemo", zhKeys);
        Assert.Equal("任务执行中", zh.Get("Emit.RunningTitle"));
        Assert.Equal("Task Running", en.Get("Emit.RunningTitle"));
        Assert.Equal("执行中", zh.Get("State.Running"));
        Assert.Equal("Running", en.Get("State.Running"));
        Assert.Equal("任务正在后台执行", zh.Get("Island.CardRunningSubtitle"));
        Assert.Equal("Running in background", en.Get("Island.CardRunningSubtitle"));
    }

    [Fact]
    public void Finish_PersistsThroughInjectedCallback()
    {
        var saved = 0;
        var vm = new ViewModels.OnboardingViewModel(
            new LocalizationService("zh-CN", regionHint: () => "zh-CN"),
            () => "summary",
            () => Task.CompletedTask,
            () => saved++);

        Assert.True(vm.IsStep1);
        vm.Next();
        vm.Next();
        Assert.True(vm.IsStep3);
        Assert.False(vm.CanGoNext);
        vm.Finish();
        Assert.Equal(1, saved);
        vm.Dispose();
    }

    private static string Read(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AgentCue.App", relative);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}
