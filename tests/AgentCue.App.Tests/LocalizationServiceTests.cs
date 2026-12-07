using AgentCue.App.Services;

namespace AgentCue.App.Tests;

public class LocalizationServiceTests
{
    [Theory]
    // 时区 Id（Windows 命名 + IANA 命名）→ 中文
    [InlineData("China Standard Time", "zh-CN")]
    [InlineData("Asia/Shanghai", "zh-CN")]
    [InlineData("Taipei Standard Time", "zh-CN")]
    [InlineData("Asia/Hong_Kong", "zh-CN")]
    // 区域码 → 中文
    [InlineData("CN", "zh-CN")]
    [InlineData("HKG", "zh-CN")]
    // 语言标签 → 中文
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-TW", "zh-CN")]
    [InlineData("zh", "zh-CN")]
    // 非中文环境 → 英文
    [InlineData("Pacific Standard Time", "en-US")]
    [InlineData("Europe/London", "en-US")]
    [InlineData("US", "en-US")]
    [InlineData("en-US", "en-US")]
    [InlineData("de-DE", "en-US")]
    public void Auto_ResolvesFromTimeZoneAndRegion(string regionHint, string expected)
    {
        var service = new LocalizationService("auto", regionHint: () => regionHint);

        Assert.Equal(expected, service.ResolvedLanguage);
        Assert.Equal(expected == "zh-CN", service.IsChinese);
    }

    [Fact]
    public void Auto_UsesTimeZoneFirst_NotUiLanguage()
    {
        // 用户场景：系统语言是英文，但时区在中国 → 应显示中文。
        var service = new LocalizationService("auto", regionHint: () => "China Standard Time");
        Assert.Equal("zh-CN", service.ResolvedLanguage);

        // 反过来：系统语言中文但时区在美国 → 显示英文。
        var reversed = new LocalizationService("auto", regionHint: () => "Pacific Standard Time");
        Assert.Equal("en-US", reversed.ResolvedLanguage);
    }

    [Fact]
    public void Auto_FallsBackToEnglishForUnknownRegion()
    {
        var service = new LocalizationService("auto", regionHint: () => "");

        Assert.Equal("en-US", service.ResolvedLanguage);
    }

    [Fact]
    public void DetectRegionHint_ReturnsNonEmptyOnRealMachine()
    {
        // 真实探测不应抛异常，且必须给出可用于判定的线索。
        var hint = LocalizationService.DetectRegionHint();

        Assert.False(string.IsNullOrWhiteSpace(hint));
    }

    [Theory]
    [InlineData("China Standard Time", true)]
    [InlineData("Asia/Shanghai", true)]
    [InlineData("CN", true)]
    [InlineData("156", true)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("Pacific Standard Time", false)]
    [InlineData("US", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsChineseRegion_ClassifiesHints(string? hint, bool expected)
    {
        Assert.Equal(expected, LocalizationService.IsChineseRegion(hint));
    }

    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("en-US", "en-US")]
    public void ExplicitLanguage_WinsOverRegion(string configured, string expected)
    {
        // 无论时区如何，显式选择必须被尊重。
        var service = new LocalizationService(configured, regionHint: () => "Pacific Standard Time");
        Assert.Equal(expected, service.ResolvedLanguage);

        var reversed = new LocalizationService(configured, regionHint: () => "China Standard Time");
        Assert.Equal(expected, reversed.ResolvedLanguage);
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData("   ", "auto")]
    [InlineData("AUTO", "auto")]
    [InlineData("zh-cn", "zh-CN")]
    [InlineData("EN-us", "en-US")]
    [InlineData("klingon", "auto")]
    public void Normalize_MapsToThreeValidValues(string? input, string expected)
    {
        Assert.Equal(expected, LocalizationService.Normalize(input));
    }

    [Fact]
    public void Catalogs_HaveIdenticalKeySets()
    {
        var zh = LocalizationService.KeysFor("zh-CN").OrderBy(key => key, StringComparer.Ordinal).ToArray();
        var en = LocalizationService.KeysFor("en-US").OrderBy(key => key, StringComparer.Ordinal).ToArray();

        // 中英字典必须 100% 对称，任何一侧缺键都会在切换语言时露出原文/键名。
        Assert.Equal(zh, en);
        Assert.NotEmpty(zh);
        Assert.Equal(LocalizationService.AllKeys.Count, zh.Length);
    }

    [Fact]
    public void BothCatalogs_ResolveEveryKeyWithoutFallingBackToKeyName()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");

        foreach (var key in LocalizationService.AllKeys)
        {
            var zhText = zh.Get(key);
            var enText = en.Get(key);

            Assert.False(string.IsNullOrWhiteSpace(zhText), "zh-CN 缺少键: " + key);
            Assert.False(string.IsNullOrWhiteSpace(enText), "en-US 缺少键: " + key);
            Assert.NotEqual(key, zhText);
            Assert.NotEqual(key, enText);
        }
    }

    [Fact]
    public void RequiredUiAreas_AreCovered()
    {
        // 灵动岛 / 托盘 / 自检窗三类界面各自的核心文案必须存在。
        string[] required =
        [
            "Island.Header",
            "Island.ClearAll",
            "Island.CardDefaultSubtitle",
            "Island.IdleHint",
            "Tray.ToggleIsland",
            "Tray.EnvironmentCheck",
            "Tray.ClearAll",
            "Tray.AutoStart",
            "Tray.OpenConfig",
            "Tray.OpenDiagnostics",
            "Tray.Exit",
            "Tray.Language",
            "Setup.Title",
            "Setup.SystemHeading",
            "Setup.BrowserHeading",
            "Setup.HookHeading",
            "Setup.StatusReady",
            "Setup.StatusPending",
            "Setup.Recheck",
            "Setup.Footer"
        ];

        var all = LocalizationService.AllKeys.ToHashSet(StringComparer.Ordinal);
        foreach (var key in required)
        {
            Assert.Contains(key, all);
        }
    }

    [Fact]
    public void Get_ProducesLanguageSpecificText()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");

        Assert.Equal("全部清空", zh.Get("Island.ClearAll"));
        Assert.Equal("Clear all", en.Get("Island.ClearAll"));
        Assert.NotEqual(zh.Get("Tray.Exit"), en.Get("Tray.Exit"));
    }

    [Fact]
    public void DismissLabel_IsLocalizedInBothLanguages()
    {
        // P1-1 回归：MainWindow 的"忽略"tooltip 已改为绑定 DismissLabel，
        // 因此这个键必须在两种语言下都有非空且不同的值。
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        var en = new LocalizationService("en-US", regionHint: () => "en-US");

        Assert.Equal("忽略", zh.Get("Island.Dismiss"));
        Assert.Equal("Dismiss", en.Get("Island.Dismiss"));
        Assert.NotEqual(zh.Get("Island.Dismiss"), en.Get("Island.Dismiss"));
    }

    [Fact]
    public void Format_FillsPlaceholders()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        Assert.Equal("待处理任务 (7)", zh.Format("Island.Header", 7));

        var en = new LocalizationService("en-US", regionHint: () => "en-US");
        Assert.Equal("Pending tasks (7)", en.Format("Island.Header", 7));
    }

    [Fact]
    public void Format_IgnoresExtraArgumentsInsteadOfThrowing()
    {
        var zh = new LocalizationService("zh-CN", regionHint: () => "zh-CN");
        // 参数多于占位符时 string.Format 会忽略多余的，绝不抛异常给 UI。
        Assert.Equal("待处理任务 (1)", zh.Format("Island.Header", 1, 2, 3));
    }

    [Fact]
    public void SetLanguage_TriggersEventAndPersists()
    {
        var persisted = new List<string>();
        var raised = 0;
        var service = new LocalizationService(
            "zh-CN",
            persist: persisted.Add,
            regionHint: () => "zh-CN");
        service.LanguageChanged += () => raised++;

        service.SetLanguage("en-US");

        Assert.Equal("en-US", service.ConfiguredLanguage);
        Assert.Equal("en-US", service.ResolvedLanguage);
        Assert.Equal(["en-US"], persisted);
        Assert.Equal(1, raised);

        // 切到同一语言不应重复落盘或重复触发事件。
        service.SetLanguage("en-US");
        Assert.Single(persisted);
        Assert.Equal(1, raised);

        service.SetLanguage("auto");
        Assert.Equal(["en-US", "auto"], persisted);
        Assert.Equal(2, raised);
        // auto 解析回系统语言（zh-CN）。
        Assert.Equal("zh-CN", service.ResolvedLanguage);
    }

    [Fact]
    public void SetLanguage_AlwaysPersistsEvenWhenResolvedLanguageIsUnchanged()
    {
        var persisted = new List<string>();
        var service = new LocalizationService(
            "auto",
            persist: persisted.Add,
            regionHint: () => "zh-CN");

        // auto → zh-CN：解析结果不变，但用户选择变了，必须落盘。
        service.SetLanguage("zh-CN");

        Assert.Equal(["zh-CN"], persisted);
        Assert.Equal("zh-CN", service.ResolvedLanguage);
    }

    [Fact]
    public void SetLanguage_RevisionAdvancesForBindingRefresh()
    {
        var service = new LocalizationService("zh-CN", persist: _ => { }, regionHint: () => "zh-CN");
        var before = service.Revision;

        service.SetLanguage("en-US");

        Assert.NotEqual(before, service.Revision);
    }

    [Fact]
    public void SetLanguage_PersistsRawNormalizedValue()
    {
        var persisted = new List<string>();
        var service = new LocalizationService("zh-CN", persist: persisted.Add, regionHint: () => "zh-CN");

        service.SetLanguage("EN-us");
        Assert.Equal(["en-US"], persisted);

        service.SetLanguage("garbage");
        Assert.Equal(["en-US", "auto"], persisted);
    }
}
