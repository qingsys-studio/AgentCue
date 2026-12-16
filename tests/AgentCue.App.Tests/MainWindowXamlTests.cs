using System.IO;
using System.Xml.Linq;
using AgentCue.App.Converters;

namespace AgentCue.App.Tests;

/// <summary>
/// 主窗口 XAML 的静态一致性检查。
/// <para>
/// 刻意<em>不</em>实例化窗口：XAML 里的转换器会用默认构造取
/// <see cref="AgentCue.App.Services.LocalizationService.Current"/>，
/// 那会去读真实 <c>%LOCALAPPDATA%</c>。这里只解析 XAML 文本，
/// 检查资源键与新增的待确认视觉资源都已声明、没有悬空引用。
/// </para>
/// </summary>
public class MainWindowXamlTests
{
    [Fact]
    public void MainWindowXaml_IsWellFormed()
    {
        var document = XDocument.Parse(ReadXaml());

        Assert.NotNull(document.Root);
        Assert.Equal("Window", document.Root!.Name.LocalName);
    }

    [Fact]
    public void EveryStaticResourceReference_IsDeclared()
    {
        var document = XDocument.Parse(ReadXaml());
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // 本窗口资源字典里所有 x:Key 声明（转换器、样式都算）。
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

        // 本次新增的三个待确认相关资源必须既被声明又被引用。
        foreach (var key in new[] { "CardAccent", "BoolVisibility", "CardSubtitle", "TaskStateLabel", "SourceBadgeText", "SourceBadgeBrush" })
        {
            Assert.Contains(key, declared);
            Assert.Contains(key, referenced);
        }

        var missing = referenced.Except(declared).ToArray();
        Assert.True(
            missing.Length == 0,
            "存在未在本窗口声明的 StaticResource 引用: " + string.Join(", ", missing));
    }

    [Fact]
    public void ActionRequiredVisuals_AreWiredIntoCardTemplate()
    {
        var xaml = ReadXaml();

        // 琥珀强调条、待确认角标、琥珀状态文字三处视觉表达都必须存在于卡片模板中。
        Assert.Contains("CardAccent", xaml, StringComparison.Ordinal);
        Assert.Contains("ActionRequiredBadge", xaml, StringComparison.Ordinal);
        Assert.Contains("IsActionRequired", xaml, StringComparison.Ordinal);

        // 高对比度配色：待确认 #FF9F1C / 核心亮色 #FFD166；完成态 #00F5D4。
        Assert.Contains("#FFFF9F1C", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#FFFFD166", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#FF00F5D4", xaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PillBreatheStoryboard_IsDeclaredWithAllThreeLayers()
    {
        var xaml = ReadXaml();

        Assert.Contains("PillBreatheActionRequired", xaml, StringComparison.Ordinal);
        Assert.Contains("PillBreatheCompleted", xaml, StringComparison.Ordinal);
        Assert.Contains("PillBreatheRunning", xaml, StringComparison.Ordinal);
        Assert.Contains("PillChromeGlow", xaml, StringComparison.Ordinal);
        Assert.Contains("PillDotScale", xaml, StringComparison.Ordinal);
        Assert.Contains("PillHaloScale", xaml, StringComparison.Ordinal);
        Assert.Contains("PillInnerGlow", xaml, StringComparison.Ordinal);
        Assert.Contains("#FF38BDF8", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#FF7DD3FC", xaml, StringComparison.OrdinalIgnoreCase);

        foreach (var expected in new[]
                 {
                     "From=\"8\" To=\"22\"",
                     "From=\"0.40\" To=\"0.95\"",
                     "From=\"1.0\" To=\"1.35\"",
                     "From=\"1.0\" To=\"2.1\"",
                     "From=\"0.85\" To=\"0\"",
                     "From=\"0.10\" To=\"0.26\"",
                     "From=\"6\" To=\"18\"",
                     "From=\"0.35\" To=\"0.85\"",
                     "From=\"0.08\" To=\"0.20\"",
                     "Duration=\"0:0:1.2\"",
                     "From=\"0.20\" To=\"0.48\""
                 })
        {
            Assert.Contains(expected, xaml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PillAnimation_OnlyRunsWhenPendingTasks()
    {
        var xaml = ReadXaml();

        // 空闲态必须静默：动效的启停由 code-behind 依据 IsPillActive 控制，
        // XAML 里不应出现"常驻无条件 Storyboard"。
        Assert.DoesNotContain("RepeatBehavior=\"Forever\">\r\n                </Storyboard>", xaml, StringComparison.Ordinal);
        Assert.Contains("PillSineEase", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryStoryboardTargetName_IsDeclaredInXaml()
    {
        // 关键回归：Storyboard.TargetName 指向不存在的名字时，WPF 只在运行期抛
        // InvalidOperationException（或被静默忽略），编译期完全看不出来。
        // 这里把"被引用的目标名"与"x:Name 声明"做集合比对，机械地防住这类错。
        var xaml = ReadXaml();

        var declared = System.Text.RegularExpressions.Regex
            .Matches(xaml, @"x:Name=""([^""]+)""")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        var targeted = System.Text.RegularExpressions.Regex
            .Matches(xaml, @"Storyboard\.TargetName=""([^""]+)""")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(targeted);

        var missing = targeted.Except(declared).ToArray();
        Assert.True(
            missing.Length == 0,
            "Storyboard 引用了未声明的目标名: " + string.Join(", ", missing));
    }

    [Fact]
    public void ActionRequiredConverters_HaveParameterlessConstructors()
    {
        // XAML 只能调用无参构造；这里保证注入用的重载没有把默认构造挤掉。
        Assert.NotNull(typeof(CardSubtitleConverter).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(TaskStateLabelConverter).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(CardAccentBrushConverter).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(BoolVisibilityConverter).GetConstructor(Type.EmptyTypes));
    }

    [Fact]
    public void OnClosing_HideBranchStopsHoverTimers()
    {
        var source = ReadCodeBehind();
        var hide = System.Text.RegularExpressions.Regex.Match(
            source,
            @"if \(!_allowExit\)\s*\{(?<body>.*?)\r?\n\s*\}",
            System.Text.RegularExpressions.RegexOptions.Singleline);

        Assert.True(hide.Success);
        var body = hide.Groups["body"].Value;
        Assert.Contains("_hoverExpandTimer.Stop()", body, StringComparison.Ordinal);
        Assert.Contains("_hoverCollapseTimer.Stop()", body, StringComparison.Ordinal);
        Assert.Contains("Hide()", body, StringComparison.Ordinal);
    }

    /// <summary>从测试输出目录向上找到源码树里的 MainWindow.xaml。</summary>
    private static string ReadXaml()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AgentCue.App", "MainWindow.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("未找到 src/AgentCue.App/MainWindow.xaml");
    }

    private static string ReadCodeBehind()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AgentCue.App", "MainWindow.xaml.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("未找到 src/AgentCue.App/MainWindow.xaml.cs");
    }
}
