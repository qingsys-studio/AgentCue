using System.Text.RegularExpressions;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 托盘菜单本地化的守护测试。
/// <para>
/// 背景：曾出现两个真实缺陷 ——
/// (1) 构造函数只设了 <c>Text = "AgentCue"</c> 且 <c>ApplyLanguageToMenu()</c> 从未被调用，
///     导致首次右键时大部分菜单项文本为空字符串；
/// (2) "语言" 菜单项用 <c>"语言 / Language"</c> 这种中英混排格式。
/// 这里用纯逻辑断言把这两点钉死（不实例化 WinForms 控件，避免需要消息循环）。
/// </para>
/// </summary>
public class TrayMenuLocalizationTests
{
    private static LocalizationService Zh() => new("zh-CN", regionHint: () => "China Standard Time");

    private static LocalizationService En() => new("en-US", regionHint: () => "Pacific Standard Time");

    /// <summary>托盘菜单里所有必须被本地化的键。</summary>
    private static readonly string[] TrayKeys =
    [
        "Tray.Tooltip",
        "Tray.ToggleIsland",
        "Tray.ResetIslandPosition",
        "Tray.EnvironmentCheck",
        "Tray.BrowserExtensionGuide",
        "Tray.ClearAll",
        "Tray.AutoStart",
        "Tray.SendTest",
        "Tray.OpenConfig",
        "Tray.OpenDiagnostics",
        "Tray.Exit",
        "Tray.QuickStart",
        "Tray.Feedback",
        "Tray.UpdateAvailable",
        "Tray.TrialActive",
        "Tray.TrialExpired",
        "Tray.Language",
        "Tray.LanguageAuto",
        "Tray.LanguageChinese",
        "Tray.LanguageEnglish",
        "Tray.Copyright"
    ];

    [Fact]
    public void EveryTrayKey_ResolvesToNonEmptyText_InBothLanguages()
    {
        var zh = Zh();
        var en = En();

        foreach (var key in TrayKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(zh.Get(key)), $"zh-CN 缺少托盘文案: {key}");
            Assert.False(string.IsNullOrWhiteSpace(en.Get(key)), $"en-US 缺少托盘文案: {key}");
            Assert.NotEqual(key, zh.Get(key));
            Assert.NotEqual(key, en.Get(key));
        }

        Assert.Equal("© 2026 QingSys", zh.Get("Tray.Copyright"));
        Assert.Equal("© 2026 QingSys", en.Get("Tray.Copyright"));
    }

    [Fact]
    public void LanguageMenuTitle_IsSingleLanguage_NoMixedSlashFormat()
    {
        // 回归：不允许出现 "语言 / Language" 或 "Language / 语言" 这类混排。
        var zh = Zh();
        var en = En();

        Assert.Equal("语言", zh.Get("Tray.Language"));
        Assert.Equal("Language", en.Get("Tray.Language"));

        // 结构上再兜一层：任何语言标题都不应同时包含中英文字符 + 斜杠分隔。
        foreach (var text in new[] { zh.Get("Tray.Language"), en.Get("Tray.Language") })
        {
            Assert.DoesNotMatch(new Regex(@"\s*/\s*"), text);
        }
    }

    [Fact]
    public void NoTrayEntry_MixesChineseAndEnglish()
    {
        var en = En();

        // 英文环境下不应出现汉字；
        // 但两个"语言自称"项除外——它们必须保持各自语言的本名，
        // 否则不懂当前语言的用户无法找到自己的选项。
        var selfNamedKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "Tray.LanguageChinese",
            "Tray.LanguageEnglish"
        };

        foreach (var key in TrayKeys)
        {
            if (selfNamedKeys.Contains(key))
            {
                continue;
            }

            var enText = en.Get(key);
            Assert.DoesNotMatch(new Regex(@"[\u4e00-\u9fff]"), enText);
        }

        // 语言自称在两种界面语言下保持一致。
        Assert.Equal("简体中文", Zh().Get("Tray.LanguageChinese"));
        Assert.Equal("简体中文", en.Get("Tray.LanguageChinese"));
        Assert.Equal("English", Zh().Get("Tray.LanguageEnglish"));
        Assert.Equal("English", en.Get("Tray.LanguageEnglish"));
    }

    [Fact]
    public void AutoLabel_DoesNotContainParentheticalLanguageWord()
    {
        // 旧文案是 "跟随系统 (Auto)" / "Follow system (Auto)"，括号里带英文字样。
        var zh = Zh();
        var en = En();

        Assert.DoesNotContain("Auto", zh.Get("Tray.LanguageAuto"));
        Assert.DoesNotContain("Auto", en.Get("Tray.LanguageAuto"));
        Assert.Equal("跟随系统", zh.Get("Tray.LanguageAuto"));
        Assert.Equal("Match Windows", en.Get("Tray.LanguageAuto"));
    }

    [Fact]
    public void LanguageOptions_ShowSingleLanguageSelfName()
    {
        // 三个选项各自只显示单一语言的自称，便于任何用户找到自己的语言。
        var zh = Zh();
        var en = En();

        Assert.Equal("简体中文", zh.Get("Tray.LanguageChinese"));
        Assert.Equal("简体中文", en.Get("Tray.LanguageChinese"));
        Assert.Equal("English", zh.Get("Tray.LanguageEnglish"));
        Assert.Equal("English", en.Get("Tray.LanguageEnglish"));
    }

    [Fact]
    public void DisplayName_MatchesLanguageOptionLabels()
    {
        // 气泡里提示的语言名应与菜单项一致，避免两套叫法。
        var zh = Zh();
        var en = En();

        Assert.Equal(zh.Get("Tray.LanguageChinese"), zh.DisplayName("zh-CN"));
        Assert.Equal(zh.Get("Tray.LanguageEnglish"), zh.DisplayName("en-US"));
        Assert.Equal(zh.Get("Tray.LanguageAuto"), zh.DisplayName("auto"));
        Assert.Equal(en.Get("Tray.LanguageChinese"), en.DisplayName("zh-CN"));
        Assert.Equal(en.Get("Tray.LanguageEnglish"), en.DisplayName("en-US"));
    }
}
