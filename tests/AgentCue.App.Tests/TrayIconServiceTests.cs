using System.IO;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Engine;
using AgentCue.Core.Services;
using AgentCue.Core.Storage;

namespace AgentCue.App.Tests;

/// <summary>
/// <see cref="TrayIconService"/> 的构造与菜单初始化测试。
/// <para>
/// 回归背景：曾把 <c>ApplyLanguageToMenu()</c> 放在 <c>_notifyIcon</c> 创建之前调用，
/// 而该方法第一行就写 <c>_notifyIcon.Text</c>，导致**程序一启动就弹
/// "Object reference not set to an instance of an object"**。
/// 当时的测试只覆盖了本地化字符串，没有覆盖构造时序，所以没能拦住。
/// 这里直接构造整个服务，确保任何字段初始化顺序错误都会在 CI 里炸出来。
/// </para>
/// <para>
/// 注意：这类测试必须在 STA 线程上跑（WinForms/WPF 控件要求），
/// 且会真实创建 <see cref="NotifyIcon"/>，因此用独立的 STA 线程隔离。
/// </para>
/// </summary>
public class TrayIconServiceTests
{
    /// <summary>
    /// 在 STA 线程上执行测试体，把异常原样抛回调用方。
    /// xUnit 默认线程不是 STA，直接 new WinForms 控件会崩。
    /// </summary>
    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA 测试线程超时");

        if (captured is not null)
        {
            throw new Xunit.Sdk.XunitException(
                "TrayIconService 构造或菜单初始化失败（很可能是字段初始化顺序问题）: "
                + captured.GetType().Name + ": " + captured.Message
                + Environment.NewLine + captured.StackTrace);
        }
    }

    /// <summary>在临时目录里准备一套最小可用的引擎，避免碰真实 LocalAppData。</summary>
    private static (TaskQueueEngine Engine, string Root) CreateEngine()
    {
        var root = Path.Combine(Path.GetTempPath(), "agentcue-tray-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = AppPaths.AtRoot(root);
        var engine = new TaskQueueEngine(new JsonFileQueueStore(paths.QueueSnapshotPath));
        return (engine, root);
    }

    [Fact]
    public void Constructor_DoesNotThrow_OnFreshStart()
    {
        // 这是核心回归测试：构造函数必须能在 _notifyIcon 就绪后安全地
        // 完成 ApplyLanguageToMenu()，绝不能抛 NullReferenceException。
        RunOnStaThread(() =>
        {
            var (engine, root) = CreateEngine();
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var localization = new LocalizationService("zh-CN", regionHint: () => "China Standard Time");
                var viewModel = new IslandViewModel(engine, dispatcher, localization: localization);
                var window = new MainWindow(viewModel);
                using var tray = new TrayIconService(
                    viewModel,
                    window,
                    () => { },
                    localization: localization,
                    dispatcher: dispatcher);

                Assert.NotNull(tray);
            }
            finally
            {
                TryDelete(root);
            }
        });
    }

    [Fact]
    public void MenuTexts_ArePopulatedImmediatelyAfterConstruction()
    {
        // 回归：构造完成时菜单项文本就必须非空，
        // 不能等到第一次右键（旧实现里是空字符串）。
        RunOnStaThread(() =>
        {
            var (engine, root) = CreateEngine();
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var localization = new LocalizationService("zh-CN", regionHint: () => "China Standard Time");
                var viewModel = new IslandViewModel(engine, dispatcher, localization: localization);
                var window = new MainWindow(viewModel);

                using var tray = new TrayIconService(
                    viewModel,
                    window,
                    () => { },
                    localization: localization,
                    dispatcher: dispatcher);

                // 通过反射拿菜单，检查所有可见菜单项文本都已填充。
                var menuField = typeof(TrayIconService).GetField(
                    "_menu",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(menuField);

                var menu = menuField!.GetValue(tray) as System.Windows.Forms.ContextMenuStrip;
                Assert.NotNull(menu);

                Assert.NotEmpty(menu!.Items);
                foreach (System.Windows.Forms.ToolStripItem item in menu.Items)
                {
                    if (item is System.Windows.Forms.ToolStripSeparator)
                    {
                        continue;
                    }

                    Assert.False(
                        string.IsNullOrWhiteSpace(item.Text),
                        $"菜单项未填充文本（Tag={item.Tag}）");
                }
            }
            finally
            {
                TryDelete(root);
            }
        });
    }

    [Fact]
    public void LanguageSubmenu_ContainsThreeOptions_WithNonEmptyLabels()
    {
        // 用户反馈"中英切换菜单里没有语言选项"——这里直接校验子菜单确实有 3 项且都有文字。
        RunOnStaThread(() =>
        {
            var (engine, root) = CreateEngine();
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var localization = new LocalizationService("zh-CN", regionHint: () => "China Standard Time");
                var viewModel = new IslandViewModel(engine, dispatcher, localization: localization);
                var window = new MainWindow(viewModel);

                using var tray = new TrayIconService(
                    viewModel,
                    window,
                    () => { },
                    localization: localization,
                    dispatcher: dispatcher);

                var itemsField = typeof(TrayIconService).GetField(
                    "_languageItems",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(itemsField);

                var items = itemsField!.GetValue(tray) as System.Windows.Forms.ToolStripMenuItem[];
                Assert.NotNull(items);
                Assert.Equal(3, items!.Length);

                foreach (var item in items)
                {
                    Assert.False(string.IsNullOrWhiteSpace(item.Text), "语言选项文本为空");
                }

                // 三项分别对应 auto / zh-CN / en-US，且恰有一项被勾选。
                var languages = items.Select(item => item.Tag as string).ToArray();
                Assert.Contains(LocalizationService.Auto, languages);
                Assert.Contains(LocalizationService.ChineseSimplified, languages);
                Assert.Contains(LocalizationService.English, languages);
                Assert.Single(items, item => item.Checked);
            }
            finally
            {
                TryDelete(root);
            }
        });
    }

    [Fact]
    public void ExpiredTrial_DisablesIslandAndQuickStart_AndBlocksTheirClicks()
    {
        RunOnStaThread(() =>
        {
            var (engine, root) = CreateEngine();
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var localization = new LocalizationService("zh-CN", regionHint: () => "China Standard Time");
                var viewModel = new IslandViewModel(engine, dispatcher, localization: localization);
                var window = new MainWindow(viewModel);
                var onboardingOpened = false;

                using var tray = new TrayIconService(
                    viewModel,
                    window,
                    () => { },
                    localization: localization,
                    dispatcher: dispatcher,
                    showOnboarding: () => onboardingOpened = true);

                tray.SetTrialStatus(TrialStatus.Expired, 0);

                var menu = MenuOf(tray);
                var toggle = Item(menu, "menu.toggle-island");
                var quick = Item(menu, "menu.quick-start");
                var feedback = Item(menu, "menu.feedback");
                var environment = Item(menu, "menu.environment-check");
                var exit = Item(menu, "menu.exit");

                Assert.False(toggle.Enabled);
                Assert.False(quick.Enabled);
                Assert.True(feedback.Enabled);
                Assert.True(environment.Enabled);
                Assert.True(exit.Enabled);

                toggle.Enabled = true;
                quick.Enabled = true;
                toggle.PerformClick();
                quick.PerformClick();

                Assert.False(window.IsVisible);
                Assert.False(onboardingOpened);

                tray.SetTrialStatus(TrialStatus.Active, 30);
                Assert.True(Item(menu, "menu.toggle-island").Enabled);
                Assert.True(Item(menu, "menu.quick-start").Enabled);
            }
            finally
            {
                TryDelete(root);
            }
        });
    }

    private static ContextMenuStrip MenuOf(TrayIconService tray)
    {
        var menuField = typeof(TrayIconService).GetField(
            "_menu",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var menu = menuField?.GetValue(tray) as ContextMenuStrip;
        Assert.NotNull(menu);
        return menu;
    }

    private static ToolStripMenuItem Item(ContextMenuStrip menu, string tag)
    {
        var item = menu.Items.OfType<ToolStripMenuItem>().FirstOrDefault(entry => string.Equals(entry.Tag as string, tag, StringComparison.Ordinal));
        Assert.NotNull(item);
        return item;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
