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
/// <para>
/// <c>running</c> 按 <c>SourceId + ContextKey</c> 维持一张进行中卡片，
/// 后续的完成或待确认会原地翻转它；滞留过久的 running 卡片由 TTL 清理。
/// </para>
/// </summary>
public sealed class TaskQueueEngine
{
    public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(3000);

    /// <summary>running 卡片的默认存活时间。超过该时长仍无人翻转，视为僵尸并移除。</summary>
    public static readonly TimeSpan DefaultRunningTtl = TimeSpan.FromMinutes(30);

    private readonly IQueueStore _store;
    private readonly TimeSpan _debounceWindow;
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<AgentTaskEvent> _items = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TaskQueueEngine(
        IQueueStore store,
        TimeSpan? debounceWindow = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (debounceWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceWindow));
        }

        _store = store;
        _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TaskQueueEngine(IQueueStore store, RulesConfig rules, Func<DateTimeOffset>? clock = null)
        : this(store, TimeSpan.FromMilliseconds(RequireRules(rules).DebounceMilliseconds), clock)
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

    /// <summary>
    /// 移除滞留超过 <paramref name="maxAge"/> 的 running 卡片。
    /// completed 与 action-required 一律保留。没有可清理项时不写盘、不发变更。
    /// </summary>
    public async Task PruneStaleRunning(TimeSpan maxAge, CancellationToken ct = default)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge));
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<AgentTaskEvent>? snapshot = null;
        try
        {
            var now = _clock();
            if (!_items.Exists(item => IsStaleRunning(item, now, maxAge)))
            {
                return;
            }

            snapshot = await CommitAsync(
                () => _items.RemoveAll(item => IsStaleRunning(item, now, maxAge)),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (snapshot is not null)
        {
            RaiseChanged(snapshot);
        }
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
        // 同一会话（ContextKey + 非空 Subtitle）跨来源、跨状态只留一张卡。
        // running 不能只按 SourceId 分桶，否则 Cursor 与 Claude 会各留一条并一起翻转。
        var sameTask = FindSameTaskIndex(evt);
        if (sameTask >= 0)
        {
            if (evt.Timestamp >= _items[sameTask].Timestamp)
            {
                _items[sameTask] = MergeEvent(_items[sameTask], evt);
            }

            return;
        }

        // 会话编号对不上时，等待决定的卡片仍可能就是同一扇窗口里的那件事。
        // 用宿主句柄或工作区把它原地翻成 running / completed，不另起一张卡。
        if (!evt.IsActionRequired && TryFlipActionRequiredAnchor(evt))
        {
            return;
        }

        // 没有会话 UUID 时，3 秒内的跨源 running 仍可能是同一次提交：
        // Cursor 与 Claude 会各报一条，其中一条标题常回落成「任务执行中」。
        if (evt.IsRunning)
        {
            var crossSource = FindRecentCrossSourceRunningIndex(evt);
            if (crossSource >= 0)
            {
                if (evt.Timestamp >= _items[crossSource].Timestamp)
                {
                    _items[crossSource] = MergeCrossSourceRunning(_items[crossSource], evt);
                }

                return;
            }
        }

        // 没有会话标识时，running 仍按同来源 + ContextKey 重置，避免长任务被 TTL 误删。
        if (evt.IsRunning)
        {
            var runningIndex = FindLatestRunningIndex(evt.SourceId, evt.ContextKey);
            if (runningIndex >= 0)
            {
                _items[runningIndex] = MergeEvent(_items[runningIndex], evt);
                return;
            }

            _items.Add(evt);
            return;
        }

        // 进行中的卡片收到完成或待确认时原地翻转，不受防抖窗口限制。
        var activeIndex = FindLatestRunningIndex(evt.SourceId, evt.ContextKey);
        if (activeIndex >= 0)
        {
            _items[activeIndex] = MergeEvent(_items[activeIndex], evt);
            return;
        }

        if (evt.State == AgentTaskState.Completed)
        {
            // 回退：按"同来源 + 同 ContextKey + 防抖窗口"合并，用于没有会话标识的载荷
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
    /// 例外：来源优先级更高的卡片（例如 Cursor 相对 Claude）不被低优先级来源的
    /// 更高精度路由（例如 CLI 回溯到的 hwnd）抢走，否则编辑器卡片会改去激活终端。
    /// 单独的 CLI 卡片没有更高优先级的现存事件，仍保留自己的 hwnd 路由。
    /// </para>
    /// </summary>
    private static AgentTaskEvent MergeEvent(AgentTaskEvent existing, AgentTaskEvent incoming)
    {
        var existingPriority = SourcePriority(existing.SourceId);
        var incomingPriority = SourcePriority(incoming.SourceId);

        AgentTaskEvent merged;
        if (existingPriority > incomingPriority && RoutePrecision(existing.RouteType) > 0)
        {
            merged = incoming with
            {
                SourceId = existing.SourceId,
                RouteType = existing.RouteType,
                RoutePayload = new Dictionary<string, string>(existing.RoutePayload)
            };
        }
        else if (incomingPriority > existingPriority && RoutePrecision(incoming.RouteType) > 0)
        {
            merged = incoming;
        }
        else if (RoutePrecision(incoming.RouteType) < RoutePrecision(existing.RouteType))
        {
            merged = incoming with
            {
                RouteType = existing.RouteType,
                RoutePayload = new Dictionary<string, string>(existing.RoutePayload)
            };
        }
        else
        {
            merged = incoming;
        }

        if (SourcePriority(merged.SourceId) < SourcePriority(existing.SourceId))
        {
            merged = merged with { SourceId = existing.SourceId };
        }

        return PreserveRunningContext(existing, incoming, merged);
    }

    /// <summary>
    /// 同会话 running 心跳若只带兜底标题，不能盖掉已经显示的工程名或用户提示词。
    /// 时间戳照常前进；新的工具动作副标题可以换上。
    /// </summary>
    private static AgentTaskEvent PreserveRunningContext(
        AgentTaskEvent existing,
        AgentTaskEvent incoming,
        AgentTaskEvent merged)
    {
        if (!existing.IsRunning || !incoming.IsRunning || !IsFallbackHeartbeat(incoming) || !HasRealTitle(existing))
        {
            return merged;
        }

        var payload = new Dictionary<string, string>(merged.RoutePayload, StringComparer.Ordinal);
        if (!existing.RoutePayload.TryGetValue(AgentTaskEvent.TitleFallbackKey, out _))
        {
            payload.Remove(AgentTaskEvent.TitleFallbackKey);
        }

        var existingConversation = ReadPayload(existing, AgentTaskEvent.ConversationTitleKey);
        var incomingConversation = ReadPayload(incoming, AgentTaskEvent.ConversationTitleKey);
        if (existingConversation is not null
            && (incomingConversation is null || AgentTaskEvent.IsKnownFallbackTitle(incomingConversation)))
        {
            payload[AgentTaskEvent.ConversationTitleKey] = existingConversation;
        }

        var subtitle = existing.Subtitle;
        var tool = ReadPayload(incoming, AgentTaskEvent.ToolActionKey);
        if (tool is not null)
        {
            subtitle = tool;
            payload[AgentTaskEvent.ToolActionKey] = tool;
        }

        return merged with
        {
            EventId = existing.EventId,
            Title = existing.Title,
            Subtitle = subtitle,
            RoutePayload = payload
        };
    }

    private static bool IsFallbackHeartbeat(AgentTaskEvent evt)
    {
        if (AgentTaskEvent.IsKnownFallbackTitle(evt.Title))
        {
            return true;
        }

        return evt.RoutePayload.TryGetValue(AgentTaskEvent.TitleFallbackKey, out var marker)
            && marker.Equals(AgentTaskKind.Running, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasRealTitle(AgentTaskEvent evt)
    {
        return !string.IsNullOrWhiteSpace(evt.Title) && !AgentTaskEvent.IsKnownFallbackTitle(evt.Title);
    }

    /// <summary>
    /// 跨源合并时来源徽标的优先级。数值越大越该留在卡片上。
    /// Cursor 的 workspace 钩子比随后到达的 Claude terminal 钩子更能代表用户正在看的窗口。
    /// </summary>
    private static int SourcePriority(string? sourceId)
    {
        return (sourceId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "cursor" => 60,
            "opencode" => 50,
            "codex" => 40,
            "workbuddy" => 30,
            "claude" => 20,
            "chrome" or "msedge" or "edge" or "web" => 10,
            _ => 0
        };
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
    /// 不看来源，也不看 running / completed，避免同一会话先各留一张进行中卡片再分别翻转。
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
            if (!string.Equals(item.ContextKey, evt.ContextKey, StringComparison.Ordinal)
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
    /// 把一条等待决定的卡片原地翻成后续的 running / completed。
    /// 位置、事件编号和原路由都保持不变，只更新语义、标题和时间戳。
    /// </summary>
    private bool TryFlipActionRequiredAnchor(AgentTaskEvent evt)
    {
        var index = FindActionRequiredAnchor(evt);
        if (index < 0 || evt.Timestamp < _items[index].Timestamp)
        {
            return false;
        }

        _items[index] = FlipActionRequired(_items[index], evt);
        return true;
    }

    /// <summary>
    /// 在等待决定的卡片里找同一扇窗口或同一个工作区。
    /// 双方都写了宿主句柄且不一致时，视为不同窗口，不再用工作区兜底。
    /// 双方都有对话标题且不一致时，视为并行会话，不能合并。
    /// </summary>
    private int FindActionRequiredAnchor(AgentTaskEvent evt)
    {
        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        var bestHost = -1;
        var bestHostTime = DateTimeOffset.MinValue;
        var bestWorkspace = -1;
        var bestWorkspaceTime = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsActionRequired || !ConversationTitlesCompatible(item, evt))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            if (host is not null && itemHost is not null
                && !string.Equals(host, itemHost, StringComparison.Ordinal))
            {
                continue;
            }

            var hostMatch = host is not null && itemHost is not null
                && string.Equals(host, itemHost, StringComparison.Ordinal);
            if (hostMatch)
            {
                if (bestHost < 0 || item.Timestamp >= bestHostTime)
                {
                    bestHost = i;
                    bestHostTime = item.Timestamp;
                }

                continue;
            }

            if (SameWorkspace(item, evt)
                && (bestWorkspace < 0 || item.Timestamp >= bestWorkspaceTime))
            {
                bestWorkspace = i;
                bestWorkspaceTime = item.Timestamp;
            }
        }

        return bestHost >= 0 ? bestHost : bestWorkspace;
    }

    private static bool ConversationTitlesCompatible(AgentTaskEvent existing, AgentTaskEvent incoming)
    {
        var left = ReadPayload(existing, AgentTaskEvent.ConversationTitleKey);
        var right = ReadPayload(incoming, AgentTaskEvent.ConversationTitleKey);
        if (left is null || right is null)
        {
            return true;
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadPayload(AgentTaskEvent evt, string key)
    {
        if (evt.RoutePayload.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        return null;
    }

    private static AgentTaskEvent FlipActionRequired(AgentTaskEvent existing, AgentTaskEvent incoming)
    {
        var payload = new Dictionary<string, string>(existing.RoutePayload, StringComparer.Ordinal);
        foreach (var pair in incoming.RoutePayload)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                payload[pair.Key] = pair.Value;
            }
        }

        return existing with
        {
            Title = string.IsNullOrWhiteSpace(incoming.Title) ? existing.Title : incoming.Title,
            Subtitle = string.IsNullOrWhiteSpace(incoming.Subtitle) ? existing.Subtitle : incoming.Subtitle,
            Kind = incoming.Kind,
            State = incoming.State,
            Timestamp = incoming.Timestamp,
            RoutePayload = payload
        };
    }

    /// <summary>
    /// 无会话 UUID 的跨源 running 兜底：3 秒窗口内，工作区相同，或任一方是通用回退标题
    /// （「任务执行中」/ "Task Running"，以及 <c>.claude</c> 这类隐藏配置目录名）。
    /// 不同来源、不同工程、且两边都有明确标题时保持分开。
    /// </summary>
    private int FindRecentCrossSourceRunningIndex(AgentTaskEvent evt)
    {
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsRunning
                || string.Equals(item.SourceId, evt.SourceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var delta = evt.Timestamp - item.Timestamp;
            if (delta < TimeSpan.Zero || delta >= _debounceWindow)
            {
                continue;
            }

            if (!SameWorkspace(item, evt)
                && !IsGenericFallbackTitle(item.Title)
                && !IsGenericFallbackTitle(evt.Title))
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

    /// <summary>
    /// 跨源 running 合并：路由与来源走既有优先级；后到的低优先级事件不得改写工程身份，
    /// 通用回退标题也不得盖掉已经有的工程名。
    /// </summary>
    private static AgentTaskEvent MergeCrossSourceRunning(AgentTaskEvent existing, AgentTaskEvent incoming)
    {
        var merged = MergeEvent(existing, incoming);
        if (SourcePriority(incoming.SourceId) < SourcePriority(existing.SourceId))
        {
            merged = merged with { ContextKey = existing.ContextKey };
        }

        if (IsGenericFallbackTitle(merged.Title) && !IsGenericFallbackTitle(existing.Title))
        {
            merged = merged with { Title = existing.Title };
        }

        return merged;
    }

    private static bool SameWorkspace(AgentTaskEvent left, AgentTaskEvent right)
    {
        if (!string.IsNullOrWhiteSpace(left.ContextKey)
            && string.Equals(left.ContextKey, right.ContextKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftPath = WorkspacePath(left);
        var rightPath = WorkspacePath(right);
        return leftPath is not null
            && rightPath is not null
            && string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
    }

    private static string? WorkspacePath(AgentTaskEvent evt)
    {
        if (evt.RoutePayload.TryGetValue("workspacePath", out var path) && !string.IsNullOrWhiteSpace(path))
        {
            return path.Trim().TrimEnd('\\', '/');
        }

        return null;
    }

    private static bool IsGenericFallbackTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var text = title.Trim();
        if (text.StartsWith('.'))
        {
            return true;
        }

        return text.Equals("任务执行中", StringComparison.Ordinal)
            || text.Equals("Task Running", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 找到同 <c>SourceId + ContextKey</c> 的最近一条 running 卡片。
    /// </summary>
    private int FindLatestRunningIndex(string sourceId, string contextKey)
    {
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsRunning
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

    private static bool IsStaleRunning(AgentTaskEvent item, DateTimeOffset now, TimeSpan maxAge)
    {
        return item.IsRunning && now - item.Timestamp > maxAge;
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
        // 非法或缺失取值都会在这里收敛为三个合法值之一。
        return evt with { RoutePayload = payload, Kind = AgentTaskKind.Normalize(evt.Kind) };
    }

    private static RulesConfig RequireRules(RulesConfig rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules;
    }
}
