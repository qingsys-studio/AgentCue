using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Core.Engine;

/// <summary>
/// 线程安全的待办队列。相同 <c>SourceId + ContextKey</c> 的 <see cref="AgentTaskState.Completed"/>
/// 事件以最新一条的时间戳为锚：时间差小于防抖窗口则原位替换，否则追加为新项。
/// <para>
/// 合并只按来源与会话判定，不比较 <see cref="AgentTaskEvent.Kind"/>：
/// 同一会话在秒级内可能由"完成"翻转为"等待确认"，那是同一件事的最新状态，
/// 必须允许更新而不是各留一张卡片。
/// </para>
/// </summary>
public sealed class TaskQueueEngine
{
    public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(3000);

    private readonly IQueueStore _store;
    private readonly TimeSpan _debounceWindow;
    private readonly List<AgentTaskEvent> _items = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TaskQueueEngine(IQueueStore store, TimeSpan? debounceWindow = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (debounceWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceWindow));
        }

        _store = store;
        _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
    }

    public TaskQueueEngine(IQueueStore store, RulesConfig rules)
        : this(store, TimeSpan.FromMilliseconds(RequireRules(rules).DebounceMilliseconds))
    {
    }

    public event EventHandler<QueueChangedEventArgs>? QueueChanged;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AgentTaskEvent> snapshot;
        try
        {
            var loaded = await _store.LoadAsync(ct).ConfigureAwait(false);
            _items.Clear();
            if (loaded is not null)
            {
                foreach (var item in loaded)
                {
                    _items.Add(Copy(item));
                }
            }

            snapshot = SnapshotItems();
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);
    }

    public async Task EnqueueEventAsync(AgentTaskEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var stored = Copy(evt);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AgentTaskEvent> snapshot;
        try
        {
            snapshot = await CommitAsync(() => ApplyEnqueue(stored), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);
    }

    public async Task DismissAsync(string eventId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventId);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AgentTaskEvent>? snapshot;
        try
        {
            if (!_items.Exists(item => item.EventId == eventId))
            {
                return;
            }

            snapshot = await CommitAsync(
                () => _items.RemoveAll(item => item.EventId == eventId),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);
    }

    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AgentTaskEvent>? snapshot;
        try
        {
            if (_items.Count == 0)
            {
                return;
            }

            snapshot = await CommitAsync(() => _items.Clear(), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        RaiseChanged(snapshot);
    }

    public IReadOnlyList<AgentTaskEvent> GetSnapshot()
    {
        _gate.Wait();
        try
        {
            return SnapshotItems();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<AgentTaskEvent>> CommitAsync(Action mutate, CancellationToken ct)
    {
        var backup = _items.ToArray();
        try
        {
            mutate();
            var snapshot = SnapshotItems();
            await _store.SaveAsync(snapshot, ct).ConfigureAwait(false);
            return snapshot;
        }
        catch
        {
            _items.Clear();
            _items.AddRange(backup);
            throw;
        }
    }

    /// <summary>
    /// 入队并按任务身份合并。
    /// <para>
    /// 合并优先级：
    /// <list type="number">
    ///   <item><b>同一任务身份</b>（相同 <c>ContextKey</c> + 相同 <c>Subtitle</c> 会话）
    ///         永远只保留一张卡，<b>不区分来源、不受防抖窗口限制</b>。
    ///         这是必需的：Cursor 的 <c>hooks.stop</c> 与 Claude Code 的 <c>hooks.Stop</c>
    ///         会同时对同一会话各上报一次（实测相隔约 28ms），而一次任务也可能触发多轮
    ///         Stop。若只按"来源 + 时间窗"判定，同一次任务会在灵动岛里堆出多条重复卡片
    ///         （例如 3 轮 × 2 来源 = 6 条）。</item>
    ///   <item><b>同来源 + 同 <c>ContextKey</c> 且在防抖窗口内</b>：兼容没有会话标识的
    ///         载荷（浏览器 Toast 等）。</item>
    /// </list>
    /// 合并时<b>刻意不比较 <see cref="AgentTaskEvent.Kind"/></b>：同一次交互可能从
    /// <c>completed</c> 翻转为 <c>action-required</c>（或反之），那是同一件事的最新状态，
    /// 各留一张卡会让用户点掉一张后还看到过时提醒。
    /// </para>
    /// </summary>
    private void ApplyEnqueue(AgentTaskEvent evt)
    {
        if (evt.State == AgentTaskState.Completed)
        {
            // 1) 同一任务身份：只保留一张，内容跟随最新上报（含来源、标题、Kind、载荷）。
            var sameTask = FindSameTaskIndex(evt);
            if (sameTask >= 0)
            {
                if (evt.Timestamp >= _items[sameTask].Timestamp)
                {
                    _items[sameTask] = MergeEvent(_items[sameTask], evt);
                }

                // 已有更新的同任务卡片时，这条只是迟到的旧事件：丢弃，不再新增重复项。
                return;
            }

            // 2) 回退：按"同来源 + 同 ContextKey + 防抖窗口"合并，用于没有会话标识的载荷
            //    （浏览器 Toast 等），以及旧版本只带 Title 的钩子事件。
            //    但若双方都有会话标识且不同，说明是同一工作区里的**另一个并行会话**，
            //    那是并行的另一件事，绝不能被时间窗误并成一张。
            var matchIndex = FindLatestMergeableIndex(evt.SourceId, evt.ContextKey);
            if (matchIndex >= 0 && CanMergeIgnoringSession(evt, _items[matchIndex]))
            {
                var delta = evt.Timestamp - _items[matchIndex].Timestamp;
                if (delta >= TimeSpan.Zero && delta < _debounceWindow)
                {
                    _items[matchIndex] = MergeEvent(_items[matchIndex], evt);
                    return;
                }
            }
        }

        _items.Add(evt);
    }

    /// <summary>
    /// 合并两条同任务事件：内容跟随最新一条，但<b>路由不得降级</b>。
    /// <para>
    /// 为什么需要专门保护路由：同一个工作区的任务常被两套钩子各上报一次——
    /// Cursor 的 stop 钩子走 <c>--route workspace</c>（能精确点到编辑器窗口），
    /// Claude Code 的 Stop 钩子走 <c>--route terminal</c>（点到终端）。
    /// 实测后者稳定晚 20-50ms 到达，若直接整条覆盖，卡片就会携带 terminal 路由，
    /// 用户点击时被终端路由接管，弹出的是 PowerShell 黑窗而不是 Cursor 窗口。
    /// </para>
    /// <para>
    /// 因此：新事件的 <see cref="AgentTaskEvent.RouteType"/> 精度低于现存卡片时，
    /// 保留原路由与原载荷，仅更新标题、副标题、Kind、时间戳等语义字段；
    /// 精度更高或相同时，整体采用新事件。
    /// </para>
    /// </summary>
    private static AgentTaskEvent MergeEvent(AgentTaskEvent existing, AgentTaskEvent incoming)
    {
        if (RoutePrecision(incoming.RouteType) < RoutePrecision(existing.RouteType))
        {
            // 保留更精确的路由与载荷，其余字段跟随最新事件。
            return incoming with
            {
                RouteType = existing.RouteType,
                RoutePayload = new Dictionary<string, string>(existing.RoutePayload)
            };
        }

        return incoming;
    }

    /// <summary>
    /// 路由精度排序：数值越大越能精确定位到具体窗口。
    /// <list type="bullet">
    ///   <item><c>hwnd</c> = 4：直接给定窗口句柄，最精确</item>
    ///   <item><c>workspace</c> = 3：按工程目录名匹配编辑器窗口</item>
    ///   <item><c>app-window</c> = 2：按进程名加标题匹配</item>
    ///   <item><c>terminal</c> = 1：按终端线索匹配，容易落到黑窗上</item>
    ///   <item>其它 / 空 = 0</item>
    /// </list>
    /// </summary>
    private static int RoutePrecision(string? routeType)
    {
        return (routeType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "hwnd" => 4,
            "workspace" => 3,
            "app-window" => 2,
            "terminal" => 1,
            _ => 0
        };
    }

    /// <summary>
    /// 防抖回退是否适用：只要有一方缺少会话标识，就仍按时间窗合并（向后兼容）；
    /// 双方都有标识时必须是同一个会话——不同会话是并行的不同任务。
    /// </summary>
    private static bool CanMergeIgnoringSession(AgentTaskEvent incoming, AgentTaskEvent existing)
    {
        if (string.IsNullOrWhiteSpace(incoming.Subtitle) || string.IsNullOrWhiteSpace(existing.Subtitle))
        {
            return true;
        }

        return string.Equals(incoming.Subtitle, existing.Subtitle, StringComparison.Ordinal);
    }

    /// <summary>
    /// 找到"同一任务"的已存在卡片：<c>ContextKey</c> 与 <c>Subtitle</c>（会话标识）都相同。
    /// <para>
    /// 二者缺一不可：只有 <c>ContextKey</c>（工作区）会把同一工作区里的不同会话误并成一条；
    /// 缺 <c>Subtitle</c> 则无从判断任务身份，交给防抖窗口处理。
    /// </para>
    /// </summary>
    private int FindSameTaskIndex(AgentTaskEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.ContextKey) || string.IsNullOrWhiteSpace(evt.Subtitle))
        {
            return -1;
        }

        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.State != AgentTaskState.Completed
                || !string.Equals(item.ContextKey, evt.ContextKey, StringComparison.Ordinal)
                || !string.Equals(item.Subtitle, evt.Subtitle, StringComparison.Ordinal))
            {
                continue;
            }

            if (index < 0 || item.Timestamp > best)
            {
                best = item.Timestamp;
                index = i;
            }
        }

        return index;
    }

    /// <summary>
    /// 找到同 <c>SourceId + ContextKey</c> 的最近一条已完成事件（不区分 Kind）。
    /// </summary>
    private int FindLatestMergeableIndex(string sourceId, string contextKey)
    {
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.State != AgentTaskState.Completed
                || !string.Equals(item.SourceId, sourceId, StringComparison.Ordinal)
                || !string.Equals(item.ContextKey, contextKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (index < 0 || item.Timestamp >= best)
            {
                best = item.Timestamp;
                index = i;
            }
        }

        return index;
    }

    private IReadOnlyList<AgentTaskEvent> SnapshotItems()
    {
        var copy = new AgentTaskEvent[_items.Count];
        for (var i = 0; i < _items.Count; i++)
        {
            copy[i] = Copy(_items[i]);
        }

        return copy;
    }

    private void RaiseChanged(IReadOnlyList<AgentTaskEvent> snapshot)
    {
        QueueChanged?.Invoke(this, new QueueChangedEventArgs(snapshot));
    }

    private static AgentTaskEvent Copy(AgentTaskEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var payload = evt.RoutePayload is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(evt.RoutePayload);
        // Kind 归一化放在唯一的复制入口：任何来源（CLI / HTTP / 旧快照）的
        // 非法或缺失取值都会在这里收敛为两个合法值之一。
        return evt with { RoutePayload = payload, Kind = AgentTaskKind.Normalize(evt.Kind) };
    }

    private static RulesConfig RequireRules(RulesConfig rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules;
    }
}
