using AgentCue.App.Services;
using AgentCue.Routers;

namespace AgentCue.App.Tests;

/// <summary>
/// <see cref="BrowserTabUiaSwitcher"/> 的守卫行为测试。
/// <para>
/// 只验证"在根本不该启动 UIA 的输入上立即返回 <c>false</c>"，
/// 绝不构造真实浏览器进程或辅助功能树。
/// </para>
/// </summary>
public class BrowserTabUiaSwitcherTests
{
    [Fact]
    public async Task ZeroHwnd_ReturnsFalseImmediately()
    {
        var switcher = new BrowserTabUiaSwitcher(_ => { });

        var ok = await switcher.TrySwitchTabAsync(
            IntPtr.Zero,
            new BrowserTabHint("Gemini", "gemini.google.com", "chrome"),
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public async Task EmptyHint_ReturnsFalseImmediately()
    {
        var switcher = new BrowserTabUiaSwitcher(_ => { });

        var ok = await switcher.TrySwitchTabAsync(
            new IntPtr(1234),
            default,
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public async Task HintWithoutTitleOrDomain_SkipsUiaEntirely()
    {
        // 只有 appHint（没有标题也没有可用域名）时无从匹配，必须直接跳过。
        var logs = new List<string>();
        var switcher = new BrowserTabUiaSwitcher(logs.Add);

        var ok = await switcher.TrySwitchTabAsync(
            new IntPtr(1234),
            new BrowserTabHint(null, null, "chrome"),
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.False(ok);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task UnknownHwnd_FailsSafelyWithoutThrowing()
    {
        // 一个不存在的窗口句柄：UIA 抛异常必须被安全吞掉，返回 false 而不是冒泡。
        var switcher = new BrowserTabUiaSwitcher(_ => { });

        var ok = await switcher.TrySwitchTabAsync(
            new IntPtr(0x7FFFFFF0),
            new BrowserTabHint("Gemini", "gemini.google.com", "chrome"),
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.False(ok);
    }

    [Fact]
    public async Task AlreadyCancelledToken_ReturnsFalse()
    {
        var switcher = new BrowserTabUiaSwitcher(_ => { });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var ok = await switcher.TrySwitchTabAsync(
            new IntPtr(0x7FFFFFF0),
            new BrowserTabHint("Gemini", "gemini.google.com", "chrome"),
            TimeSpan.FromMilliseconds(300),
            cts.Token);

        Assert.False(ok);
    }

    [Fact]
    public async Task UnknownHwnd_RespectsHardTimeoutBudget()
    {
        // 即便 UIA 在内部耗时，调用也不能超出"预算 + 宽松余量"的范围。
        var switcher = new BrowserTabUiaSwitcher(_ => { });
        var budget = TimeSpan.FromMilliseconds(300);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await switcher.TrySwitchTabAsync(
            new IntPtr(0x7FFFFFF0),
            new BrowserTabHint("Gemini", "gemini.google.com", "chrome"),
            budget,
            CancellationToken.None);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "UIA 切换耗时异常: " + sw.Elapsed);
    }

    [Fact]
    public void BoundedTraversalDepth_IsTwelve()
    {
        // P1-1 回归：深度上限必须存在。放宽到 12 是因为 Chromium 顶栏 TabStrip
        // 在部分版本/多工具栏布局下层级会超过 6 层，原来的 6 层会在找到 Tab 前被截断。
        // 真正的防护不是深度，而是"遇 Document 立即剪枝"。
        Assert.Equal(12, BrowserTabUiaSwitcher.MaxSearchDepth);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    [InlineData(12)]
    public void MaxSearchDepth_IsLargeEnoughForChromiumTabStrip(int chromiumTabStripDepth)
    {
        // 边界：旧上限 6 层会截断较深布局；新上限必须覆盖到 12 层。
        Assert.True(
            BrowserTabUiaSwitcher.MaxSearchDepth >= chromiumTabStripDepth,
            $"深度上限 {BrowserTabUiaSwitcher.MaxSearchDepth} 不足以覆盖 {chromiumTabStripDepth} 层");
    }

    [Fact]
    public async Task ConcurrentCalls_DoNotThrowOrDeadlock()
    {
        // P1-2 回归：快速连点会并发进入。门控必须串行化且不死锁。
        var switcher = new BrowserTabUiaSwitcher(_ => { });
        var hint = new BrowserTabHint("Gemini", "gemini.google.com", "chrome");

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => switcher.TrySwitchTabAsync(
                new IntPtr(0x7FFFFFF0),
                hint,
                TimeSpan.FromMilliseconds(300),
                CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));

        // 不存在的句柄必然失败，但不能抛异常、不能死锁。
        Assert.All(results, Assert.False);
    }

    [Fact]
    public async Task SupersededRequest_IsDropped()
    {
        // P1-2：后发的请求会让先发的序号"过时"。这里只验证机制本身——
        // 序号递增且并发多次调用后 CurrentSequence 单调前进。
        var before = BrowserTabUiaSwitcher.CurrentSequence;
        var switcher = new BrowserTabUiaSwitcher(_ => { });
        var hint = new BrowserTabHint("Gemini", "gemini.google.com", "chrome");

        var tasks = Enumerable.Range(0, 3)
            .Select(_ => switcher.TrySwitchTabAsync(
                new IntPtr(0x7FFFFFF0),
                hint,
                TimeSpan.FromMilliseconds(200),
                CancellationToken.None))
            .ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(
            BrowserTabUiaSwitcher.CurrentSequence >= before + 3,
            "每次请求都应领取新的序号");
    }
}
