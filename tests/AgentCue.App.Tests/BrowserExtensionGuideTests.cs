using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 浏览器扩展安装引导窗的文案与状态判定测试。
/// <para>
/// 不实例化 WPF 窗口（需要 STA 消息循环，会让测试变脆），
/// 只守护真正容易出错的两处：
/// (1) 引导窗依赖的每个本地化键在中英两侧都存在且不为键名；
/// (2) "是否该自动弹出"的判定逻辑（用户已关闭 / 已连接 时不打扰）。
/// </para>
/// </summary>
public class BrowserExtensionGuideTests
{
    private static LocalizationService Zh() => new("zh-CN", regionHint: () => "China Standard Time");

    private static LocalizationService En() => new("en-US", regionHint: () => "Pacific Standard Time");

    /// <summary>引导窗 XAML 里绑定的全部本地化键。</summary>
    private static readonly string[] GuideKeys =
    [
        "ExtGuide.WindowTitle",
        "ExtGuide.Headline",
        "ExtGuide.Privacy",
        "ExtGuide.Capability",
        "ExtGuide.PathHeading",
        "ExtGuide.PathHint",
        "ExtGuide.CopyPath",
        "ExtGuide.OpenFolder",
        "ExtGuide.PathCopied",
        "ExtGuide.FolderOpened",
        "ExtGuide.OpenFolderFailed",
        "ExtGuide.StepsHeading",
        "ExtGuide.Step1",
        "ExtGuide.Step2",
        "ExtGuide.Step3",
        "ExtGuide.CopyChrome",
        "ExtGuide.CopyEdge",
        "ExtGuide.UriCopied",
        "ExtGuide.DontAskAgain",
        "ExtGuide.Done",
        "ExtGuide.StatusConnected",
        "ExtGuide.StatusNotConnected",
        "ExtGuide.StatusUnknown",
        "ExtGuide.Footer",
        "Tray.BrowserExtensionGuide",
        "Balloon.ExtGuide"
    ];

    [Fact]
    public void EveryGuideKey_ResolvesInBothLanguages()
    {
        var zh = Zh();
        var en = En();

        foreach (var key in GuideKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(zh.Get(key)), "zh-CN 缺少文案: " + key);
            Assert.False(string.IsNullOrWhiteSpace(en.Get(key)), "en-US 缺少文案: " + key);

            // 回退到键名说明该语言字典里确实没有这条。
            Assert.NotEqual(key, zh.Get(key));
            Assert.NotEqual(key, en.Get(key));
        }
    }

    [Fact]
    public void EnglishGuideCopy_ContainsNoChineseCharacters()
    {
        var en = En();

        foreach (var key in GuideKeys)
        {
            Assert.DoesNotMatch(@"[\u4e00-\u9fff]", en.Get(key));
        }
    }

    [Fact]
    public void PrivacyCopy_PromisesLocalOnlyInBothLanguages()
    {
        // 这是产品对用户的核心承诺，不允许在后续文案调整里被悄悄删掉。
        Assert.Contains("本地", Zh().Get("ExtGuide.Privacy"), StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", En().Get("ExtGuide.Privacy"), StringComparison.Ordinal);
    }

    [Fact]
    public void StepThree_MentionsPortAndTestCard()
    {
        // 第 3 步是唯一能自证"装好了"的环节，端口与测试卡片必须写在文案里。
        var zh = Zh().Get("ExtGuide.Step3");
        Assert.Contains("18923", zh, StringComparison.Ordinal);
        Assert.Contains("测试", zh, StringComparison.Ordinal);

        var en = En().Get("ExtGuide.Step3");
        Assert.Contains("18923", en, StringComparison.Ordinal);
        Assert.Contains("test", en, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StepThree_MentionsEnvironmentLabelForMultiProfile()
    {
        // 比特浏览器多开用户靠"环境备注"区分窗口，这条必须在说明里。
        Assert.Contains("环境备注", Zh().Get("ExtGuide.Step3"), StringComparison.Ordinal);
        Assert.Contains("Environment label", En().Get("ExtGuide.Step3"), StringComparison.Ordinal);
    }

    [Fact]
    public void CopyLabels_NameTheExactUri()
    {
        // 按钮文案必须自带地址，用户才知道点下去复制的是什么。
        Assert.Equal("复制 chrome://extensions", Zh().Get("ExtGuide.CopyChrome"));
        Assert.Equal("复制 edge://extensions", Zh().Get("ExtGuide.CopyEdge"));
        Assert.Contains("chrome://extensions", En().Get("ExtGuide.CopyChrome"), StringComparison.Ordinal);
        Assert.Contains("edge://extensions", En().Get("ExtGuide.CopyEdge"), StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionUriConstants_MatchChromeAndEdge()
    {
        Assert.Equal("chrome://extensions", AgentCue.App.Views.BrowserExtensionGuideWindow.ChromeExtensionsUri);
        Assert.Equal("edge://extensions", AgentCue.App.Views.BrowserExtensionGuideWindow.EdgeExtensionsUri);
    }

    // ---------------------------------------------------------------
    // 自动弹出判定
    // ---------------------------------------------------------------

    private static AgentCue.Core.Storage.AppPaths SandboxPaths()
    {
        var sandbox = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "agentcue-guide-" + Guid.NewGuid().ToString("N"));
        return AgentCue.Core.Storage.AppPaths.AtRoot(sandbox);
    }

    [Fact]
    public void ShouldPrompt_ReturnsTrue_WhenNeverDismissedAndNotConnected()
    {
        var service = new BrowserExtensionService(SandboxPaths(), diagnosticsEnabled: false, probeConnected: () => false);
        var rules = AgentCue.Core.Config.RulesConfig.CreateDefault();

        Assert.True(service.ShouldPromptOnStartup(rules));
    }

    [Fact]
    public void ShouldPrompt_ReturnsFalse_WhenUserDismissed()
    {
        var service = new BrowserExtensionService(SandboxPaths(), diagnosticsEnabled: false, probeConnected: () => false);
        var rules = AgentCue.Core.Config.RulesConfig.CreateDefault();
        rules.BrowserExtensionGuideDismissed = true;

        Assert.False(service.ShouldPromptOnStartup(rules));
    }

    [Fact]
    public void ShouldPrompt_ReturnsFalse_WhenExtensionAlreadyConnected()
    {
        var service = new BrowserExtensionService(SandboxPaths(), diagnosticsEnabled: false, probeConnected: () => true);
        var rules = AgentCue.Core.Config.RulesConfig.CreateDefault();

        Assert.False(service.ShouldPromptOnStartup(rules));
    }

    [Fact]
    public void ShouldPrompt_TreatsUnknownConnectionAsNotConnected()
    {
        // 采集器未运行（探测返回 null）时用户确实还没装好，应当提示。
        var service = new BrowserExtensionService(SandboxPaths(), diagnosticsEnabled: false, probeConnected: () => null);
        var rules = AgentCue.Core.Config.RulesConfig.CreateDefault();

        Assert.True(service.ShouldPromptOnStartup(rules));
    }

    [Fact]
    public void ShouldPrompt_ReturnsFalse_WhenRulesMissing()
    {
        var service = new BrowserExtensionService(SandboxPaths(), diagnosticsEnabled: false, probeConnected: () => false);

        Assert.False(service.ShouldPromptOnStartup(null));
    }

    [Fact]
    public void TargetDirectory_IsUnderAppRoot_NotTemp()
    {
        var paths = SandboxPaths();
        var service = new BrowserExtensionService(paths, diagnosticsEnabled: false);

        Assert.StartsWith(paths.RootDirectory, service.TargetDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("browser-extension", service.TargetDirectory, StringComparison.Ordinal);

        // 红线：绝不能落在 %TEMP% 下（浏览器会把路径记进配置，清理后扩展失效）。
        var temp = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        Assert.DoesNotContain(temp.TrimEnd('\\') + "\\AgentCue\\browser-extension",
            service.TargetDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SyncOnStartup_NeverThrows_AndWritesIntoSandboxOnly()
    {
        var paths = SandboxPaths();
        var service = new BrowserExtensionService(paths, diagnosticsEnabled: false);
        try
        {
            var result = service.SyncOnStartup();

            Assert.True(result.Succeeded, "内置扩展包应当能正常展开: " + result.Detail);
            Assert.True(System.IO.Directory.Exists(service.TargetDirectory));
            Assert.True(System.IO.File.Exists(System.IO.Path.Combine(service.TargetDirectory, "manifest.json")));

            // 第二次同步必须跳过，不给启动加耗时。
            Assert.Equal(ExtensionDeployOutcome.Skipped, service.SyncOnStartup().Outcome);
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(paths.RootDirectory))
                {
                    System.IO.Directory.Delete(paths.RootDirectory, recursive: true);
                }
            }
            catch (System.IO.IOException)
            {
            }
        }
    }
}
