using System.Windows.Automation;
using AgentCue.Core.Diagnostics;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// 基于 Windows UI Automation 的浏览器标签页切换器。
/// <para>
/// 设计上只做"尽力而为"的一次尝试：
/// <list type="bullet">
///   <item>全程在后台线程执行，绝不占用 WPF UI 线程；</item>
///   <item>受硬超时保护（默认 300ms），超时即放弃，浏览器窗口保持已置顶状态；</item>
///   <item>任何 COM / UIA 异常都被吞掉并降级为 <c>false</c>，不让路由流程失败。</item>
/// </list>
/// </para>
/// <para>
/// 遍历策略（避免全量网页 DOM 扫描）：从浏览器根节点做<b>有界广度优先</b>遍历，
/// 最大深度 6 层；一旦遇到 <see cref="ControlType.Document"/> 立即剪枝——
/// 那是网页渲染树，节点数以千计且与本功能无关。只收集命中
/// <see cref="ControlType.Tab"/> 的容器，并在其下取 <see cref="ControlType.TabItem"/>。
/// </para>
/// <para>
/// 并发策略：<see cref="SemaphoreSlim"/> 串行化 + 全局递增序号。
/// 用户在等待门控期间又点了别的卡片时，旧请求会发现自己的序号已过时并主动放弃，
/// 杜绝"后到的任务把焦点抢回旧标签页"。
/// </para>
/// </summary>
public sealed class BrowserTabUiaSwitcher : IBrowserTabSwitcher
{
    /// <summary>BFS 最大深度：浏览器标签条通常在根下 3-5 层，6 层足够且能挡住深树。</summary>
    public const int MaxSearchDepth = 6;

    /// <summary>全局请求序号：只有序号最新的请求才允许执行 Select()/Invoke()。</summary>
    private static long _requestSequence;

    /// <summary>全局串行门控：同一时刻只有一个 UIA 切换在跑，避免并发抢焦点。</summary>
    private static readonly SemaphoreSlim SwitchGate = new(1, 1);

    private readonly Action<string> _log;

    public BrowserTabUiaSwitcher(Action<string>? log = null, bool diagnosticsEnabled = true)
    {
        _log = log ?? (message => DiagnosticLog.Write("uia", message, diagnosticsEnabled));
    }

    /// <summary>当前已发出的请求序号（供测试与诊断观察）。</summary>
    internal static long CurrentSequence => Interlocked.Read(ref _requestSequence);

    public Task<bool> TrySwitchTabAsync(
        IntPtr browserHwnd,
        BrowserTabHint hint,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (browserHwnd == IntPtr.Zero || hint.IsEmpty)
        {
            return Task.FromResult(false);
        }

        // 标题与域名两条主规则都没有料时，切换注定失败，连 UIA 都不必启动。
        if (!HasActionableHint(hint))
        {
            return Task.FromResult(false);
        }

        // 领取序号：后续任一更新请求都会让本次序号"过时"。
        var sequence = Interlocked.Increment(ref _requestSequence);
        return Task.Run(() => SwitchCore(browserHwnd, hint, timeout, sequence, ct), CancellationToken.None);
    }

    private static bool HasActionableHint(BrowserTabHint hint)
    {
        return !string.IsNullOrWhiteSpace(hint.TabTitle)
            || !string.IsNullOrWhiteSpace(BrowserTabMatcher.DomainKeyword(hint.TabDomain));
    }

    private bool SwitchCore(
        IntPtr browserHwnd,
        BrowserTabHint hint,
        TimeSpan timeout,
        long sequence,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var enteredGate = false;
        try
        {
            if (IsOverBudget(started, timeout, ct))
            {
                return false;
            }

            // 串行门控：等不到（超时/被更新的请求抢占）就直接放弃，不排队堆积。
            var waitBudget = RemainingBudget(started, timeout);
            if (!SwitchGate.Wait(waitBudget <= TimeSpan.Zero ? TimeSpan.Zero : waitBudget, ct))
            {
                _log("tab-switch gate-busy");
                return false;
            }

            enteredGate = true;

            // 拿到门之后再看一次：等待期间若已有点击，本次就是过时请求。
            if (IsStale(sequence) || IsOverBudget(started, timeout, ct))
            {
                _log("tab-switch superseded");
                return false;
            }

            var root = AutomationElement.FromHandle(browserHwnd);
            if (root is null || IsOverBudget(started, timeout, ct))
            {
                return false;
            }

            var names = CollectTabNames(root, started, timeout, ct, out var tabs);
            if (names.Count == 0 || tabs.Count == 0)
            {
                _log("tab-switch no-tabitem");
                return false;
            }

            var index = BrowserTabMatcher.SelectBestIndex(names, hint);
            if (index < 0 || index >= tabs.Count)
            {
                _log(
                    "tab-switch no-match tabs="
                    + names.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return false;
            }

            // 最后一道关：真正点下去之前再确认没有更新的请求插队。
            if (IsStale(sequence) || IsOverBudget(started, timeout, ct))
            {
                _log("tab-switch superseded-before-select");
                return false;
            }

            return SelectTab(tabs[index], names[index]);
        }
        catch (ElementNotAvailableException)
        {
            // 浏览器在枚举过程中关掉了窗口 / 切换了进程：视为未命中。
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // COM 异常（含 RPC_E_*）、超时、UIA 内部错误：一律降级。
            _log("tab-switch exception " + ex.GetType().Name);
            return false;
        }
        finally
        {
            if (enteredGate)
            {
                SwitchGate.Release();
            }
        }
    }

    /// <summary>序号已不是最新 → 说明期间有更新的点击，本次必须让位。</summary>
    private static bool IsStale(long sequence)
    {
        return Interlocked.Read(ref _requestSequence) != sequence;
    }

    /// <summary>
    /// 有界 BFS：深度上限 <see cref="MaxSearchDepth"/>，遇到 Document 剪枝。
    /// 只收集 <see cref="ControlType.Tab"/>，再在其直接子节点里取 TabItem。
    /// </summary>
    private List<string> CollectTabNames(
        AutomationElement root,
        DateTimeOffset started,
        TimeSpan timeout,
        CancellationToken ct,
        out List<AutomationElement> tabs)
    {
        tabs = [];
        var names = new List<string>();

        var tabItems = new List<AutomationElement>();
        foreach (var tabContainer in FindTabContainers(root, started, timeout, ct))
        {
            if (IsOverBudget(started, timeout, ct))
            {
                break;
            }

            CollectTabItems(tabContainer, tabItems, started, timeout, ct);
        }

        foreach (var item in tabItems)
        {
            AppendTab(item, names, tabs);
        }

        return names;
    }

    /// <summary>
    /// 有界广度优先查找 <see cref="ControlType.Tab"/> 容器。
    /// 关键剪枝：命中 <see cref="ControlType.Document"/> 的子树整体跳过（网页 DOM）。
    /// </summary>
    private static List<AutomationElement> FindTabContainers(
        AutomationElement root,
        DateTimeOffset started,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var found = new List<AutomationElement>();
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            if (IsOverBudget(started, timeout, ct))
            {
                break;
            }

            var (element, depth) = queue.Dequeue();
            if (depth >= MaxSearchDepth)
            {
                continue;
            }

            AutomationElement? child;
            try
            {
                child = TreeWalker.ControlViewWalker.GetFirstChild(element);
            }
            catch (Exception)
            {
                continue;
            }

            while (child is not null)
            {
                if (IsOverBudget(started, timeout, ct))
                {
                    break;
                }

                ControlType? type = null;
                try
                {
                    type = child.Current.ControlType;
                }
                catch (Exception)
                {
                    // 元素在遍历期间消失：跳过它，继续兄弟节点。
                }

                if (type is not null)
                {
                    if (type == ControlType.Tab)
                    {
                        found.Add(child);
                    }
                    else if (type != ControlType.Document)
                    {
                        // Document = 网页渲染树，直接剪枝；其余类型继续向下有限探索。
                        queue.Enqueue((child, depth + 1));
                    }
                }

                try
                {
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        return found;
    }

    /// <summary>在 Tab 容器下取 TabItem（先看直接子节点，再有限下探一层）。</summary>
    private static void CollectTabItems(
        AutomationElement tabContainer,
        List<AutomationElement> sink,
        DateTimeOffset started,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var direct = ReadChildren(tabContainer);
        foreach (var child in direct)
        {
            if (IsOverBudget(started, timeout, ct))
            {
                return;
            }

            if (ReadControlType(child) == ControlType.TabItem)
            {
                sink.Add(child);
            }
        }

        if (sink.Count > 0)
        {
            return;
        }

        // Chromium 某些版本把 TabItem 包在一层中间容器里：只多下探一层。
        foreach (var child in direct)
        {
            foreach (var grandChild in ReadChildren(child))
            {
                if (IsOverBudget(started, timeout, ct))
                {
                    return;
                }

                if (ReadControlType(grandChild) == ControlType.TabItem)
                {
                    sink.Add(grandChild);
                }
            }
        }
    }

    private static List<AutomationElement> ReadChildren(AutomationElement element)
    {
        var children = new List<AutomationElement>();
        AutomationElement? child;
        try
        {
            child = TreeWalker.ControlViewWalker.GetFirstChild(element);
        }
        catch (Exception)
        {
            return children;
        }

        while (child is not null)
        {
            children.Add(child);
            try
            {
                child = TreeWalker.ControlViewWalker.GetNextSibling(child);
            }
            catch (Exception)
            {
                break;
            }
        }

        return children;
    }

    private static ControlType? ReadControlType(AutomationElement element)
    {
        try
        {
            return element.Current.ControlType;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void AppendTab(AutomationElement item, List<string> names, List<AutomationElement> tabs)
    {
        try
        {
            names.Add(item.Current.Name ?? string.Empty);
        }
        catch (Exception)
        {
            // 单个元素读取失败就记空名，保持名字与元素一一对应。
            names.Add(string.Empty);
        }

        tabs.Add(item);
    }

    /// <summary>优先 <c>SelectionItemPattern.Select()</c>，不可用时回退 <c>InvokePattern.Invoke()</c>。</summary>
    private bool SelectTab(AutomationElement tab, string name)
    {
        try
        {
            if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection)
                && selection is SelectionItemPattern selector)
            {
                selector.Select();
                _log("tab-switch select ok name=" + Shorten(name));
                return true;
            }
        }
        catch (Exception)
        {
            // 继续尝试 Invoke。
        }

        try
        {
            if (tab.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)
                && invoke is InvokePattern invoker)
            {
                invoker.Invoke();
                _log("tab-switch invoke ok name=" + Shorten(name));
                return true;
            }
        }
        catch (Exception)
        {
        }

        _log("tab-switch pattern-unavailable name=" + Shorten(name));
        return false;
    }

    private static TimeSpan RemainingBudget(DateTimeOffset started, TimeSpan timeout)
    {
        var remaining = timeout - (DateTimeOffset.UtcNow - started);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static bool IsOverBudget(DateTimeOffset started, TimeSpan timeout, CancellationToken ct)
    {
        return ct.IsCancellationRequested || DateTimeOffset.UtcNow - started >= timeout;
    }

    private static string Shorten(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        var text = value.Trim();
        return text.Length <= 24 ? text : text[..24] + "…";
    }
}
