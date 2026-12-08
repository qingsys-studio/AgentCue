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
        foreach (var key in new[] { "CardAccent", "BoolVisibility", "CardSubtitle", "TaskStateLabel" })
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
        Assert.Contains("#FFFFB454", xaml, StringComparison.OrdinalIgnoreCase);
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
}
