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
/// 后续的完成或待确认会原地翻转它；超过 10 分钟没有心跳的 running 卡片由 TTL 清理。
/// </para>
/// </summary>
public sealed class TaskQueueEngine
{
    public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(3000);

    /// <summary>running 卡片的默认存活时间。超过 10 分钟仍没有新心跳刷新时间戳，视为僵尸并移除。</summary>
    public static readonly TimeSpan DefaultRunningTtl = TimeSpan.FromMinutes(10);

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
            var droppedRunning = false;
            if (loaded is not null)
            {
                foreach (var item in loaded)
                {
                    // 冷启动不把上次没收到 Stop 的 running 挂回灵动岛。
                    // completed 与 action-required 照常恢复。
                    if (item.IsRunning)
                    {
                        droppedRunning = true;
                        continue;
                    }

                    _items.Add(Copy(item));
                }
            }

            snapshot = SnapshotItems();
            if (droppedRunning)
            {
                try
                {
                    await _store.SaveAsync(snapshot, ct).ConfigureAwait(false);
                }
                catch
                {
                    _items.Clear();
                    foreach (var item in loaded!)
                    {
                        _items.Add(Copy(item));
                    }

                    throw;
                }
            }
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
        MergeIncoming(evt);
        RemoveWorkspaceLessRunningOnSameHost(evt);
    }

    private void MergeIncoming(AgentTaskEvent evt)
    {
        // 通知中心撤回：只推进仍在等待确认的那张 toast 卡片，不另起一张，也不把已完成的卡片打回 running。
        if (IsToastResume(evt))
        {
            ApplyToastResume(evt);
            return;
        }

        // 同源同窗口的权限 toast 只留一张。ContextKey 换成最新 toast id，撤回探测才能跟上。
        if (evt.IsActionRequired && IsToastContext(evt))
        {
            var duplicate = FindDuplicateToast(evt);
            if (duplicate >= 0)
            {
                if (evt.Timestamp >= _items[duplicate].Timestamp)
                {
                    var existing = _items[duplicate];
                    _items[duplicate] = existing with
                    {
                        ContextKey = evt.ContextKey,
                        Subtitle = string.IsNullOrWhiteSpace(evt.Subtitle) ? existing.Subtitle : evt.Subtitle,
                        Timestamp = evt.Timestamp
                    };
                }

                return;
            }
        }

        // 同一会话（ContextKey + 非空 Subtitle）跨来源、跨状态只留一张卡。
        // running 的工具心跳不走这里：副标题每一步都在变。
        var sameTask = FindSameTaskIndex(evt);
        if (sameTask >= 0)
        {
            if (evt.Timestamp >= _items[sameTask].Timestamp)
            {
                ReplaceMerged(sameTask, evt);
                if (!evt.IsActionRequired)
                {
                    RemoveMatchedActionRequired(evt);
                }
            }

            return;
        }

        // 已经有同任务 running 时先更新它。running / completed 顺带清掉同锚点的等待确认。
        // 待确认事件仍把这张 running 原地翻成等待确认。
        if (TryAcceptExistingRunning(evt))
        {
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

        // running 不比较副标题。同来源 + 同 ContextKey 的命中已经在前面处理。
        if (evt.IsRunning)
        {
            // 工具心跳没有工作区，又对不上现有窗口时，不另起一张无工程名的卡片。
            if (IsUnanchoredToolHeartbeat(evt))
            {
                return;
            }

            _items.Add(evt);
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
    /// 同会话 running 心跳不能盖掉已经显示的工程名或用户提示词。
    /// 工具动作只刷新副标题；事件编号、ContextKey 和对话标题留在原卡片上。
    /// </summary>
    private static AgentTaskEvent PreserveRunningContext(
        AgentTaskEvent existing,
        AgentTaskEvent incoming,
        AgentTaskEvent merged)
    {
        var tool = ReadPayload(incoming, AgentTaskEvent.ToolActionKey);
        var heartbeat = IsFallbackHeartbeat(incoming) || tool is not null;
        if (!existing.IsRunning || !incoming.IsRunning || !heartbeat)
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
        if (tool is not null)
        {
            subtitle = tool;
            payload[AgentTaskEvent.ToolActionKey] = tool;
        }

        var title = HasRealTitle(existing) ? existing.Title : merged.Title;
        return merged with
        {
            EventId = existing.EventId,
            ContextKey = existing.ContextKey,
            Title = title,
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
    /// 双方都有对话标题且不一致时，视为并行会话，不能合并；
    /// 通知卡片（<c>toast:</c>）与同来源的后续事件例外，避免窗口标题和提示词对不上时各留一张。
    /// 句柄和工作区都对不上时，同来源若只剩一张缺少锚点的 toast 等待卡，就地翻掉它。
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
            if (!item.IsActionRequired)
            {
                continue;
            }

            var toastSameSource = IsToastContext(item) && SameSource(item, evt);
            if (!ConversationTitlesCompatible(item, evt) && !toastSameSource)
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

            if (SameSource(item, evt)
                && SameWorkspace(item, evt)
                && (bestWorkspace < 0 || item.Timestamp >= bestWorkspaceTime))
            {
                bestWorkspace = i;
                bestWorkspaceTime = item.Timestamp;
            }
        }

        if (bestHost >= 0)
        {
            return bestHost;
        }

        if (bestWorkspace >= 0)
        {
            return bestWorkspace;
        }

        return FindSingleLooseToast(evt);
    }

    /// <summary>
    /// 同来源恰好一张 <c>toast:</c> 等待卡，且它缺少工作区或宿主句柄时，允许后续事件把它原地翻掉。
    /// 两张及以上时放弃，避免把并行的权限提示并成一条。双方句柄都有且不同的卡片不参与。
    /// </summary>
    private int FindSingleLooseToast(AgentTaskEvent evt)
    {
        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        var index = -1;
        var count = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsActionRequired || !SameSource(item, evt) || !IsToastContext(item))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            if (host is not null && itemHost is not null
                && !string.Equals(host, itemHost, StringComparison.Ordinal))
            {
                continue;
            }

            var hasWorkspace = WorkspacePath(item) is not null;
            var hasHost = itemHost is not null;
            if (hasWorkspace && hasHost)
            {
                continue;
            }

            count++;
            index = i;
        }

        return count == 1 ? index : -1;
    }

    private static bool IsToastResume(AgentTaskEvent evt)
    {
        return evt.RoutePayload.TryGetValue("toastResume", out var flag)
            && string.Equals(flag, "1", StringComparison.Ordinal);
    }

    private void ApplyToastResume(AgentTaskEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.ContextKey))
        {
            return;
        }

        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(_items[i].ContextKey, evt.ContextKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (!_items[i].IsActionRequired)
            {
                return;
            }

            var existing = _items[i];
            _items[i] = existing with
            {
                Kind = AgentTaskKind.Running,
                State = AgentTaskState.Running,
                Subtitle = string.IsNullOrWhiteSpace(evt.Subtitle) ? existing.Subtitle : evt.Subtitle,
                Timestamp = evt.Timestamp
            };
            return;
        }
    }

    /// <summary>
    /// 同源 toast 等待确认：同一扇窗口，或都没有句柄且标题相同，就地刷新，不追加。
    /// </summary>
    private int FindDuplicateToast(AgentTaskEvent evt)
    {
        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsActionRequired || !SameSource(item, evt) || !IsToastContext(item))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            var sameHost = host is not null && itemHost is not null
                && string.Equals(host, itemHost, StringComparison.Ordinal);
            var bothHostless = host is null && itemHost is null
                && string.Equals((item.Title ?? string.Empty).Trim(), (evt.Title ?? string.Empty).Trim(), StringComparison.Ordinal);
            if (!sameHost && !bothHostless)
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
    /// 新的 running / completed 命中已有 running 时更新它，并清掉同锚点的等待确认。
    /// </summary>
    private bool TryAcceptExistingRunning(AgentTaskEvent evt)
    {
        var runningIndex = FindLatestRunningIndex(evt);
        if (runningIndex < 0 && evt.IsRunning)
        {
            runningIndex = FindSameWindowRunningIndex(evt);
        }

        if (runningIndex < 0)
        {
            return false;
        }

        if (evt.Timestamp >= _items[runningIndex].Timestamp)
        {
            ReplaceMerged(runningIndex, evt);
            if (!evt.IsActionRequired)
            {
                RemoveMatchedActionRequired(evt);
            }
        }

        return true;
    }

    /// <summary>
    /// 同来源的等待确认，在同窗口、同工作区，或更早的 toast 上，不能和执行中/已完成并存。
    /// </summary>
    private void RemoveMatchedActionRequired(AgentTaskEvent evt)
    {
        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (!item.IsActionRequired || !SameSource(item, evt))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            var sameHost = host is not null && itemHost is not null
                && string.Equals(host, itemHost, StringComparison.Ordinal);
            var earlierToast = IsToastContext(item) && item.Timestamp < evt.Timestamp;
            if (!sameHost && !SameWorkspace(item, evt) && !earlierToast)
            {
                continue;
            }

            _items.RemoveAt(i);
        }
    }

    private static bool IsToastContext(AgentTaskEvent evt)
    {
        return !string.IsNullOrEmpty(evt.ContextKey)
            && evt.ContextKey.StartsWith("toast:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameSource(AgentTaskEvent left, AgentTaskEvent right)
    {
        return string.Equals(left.SourceId, right.SourceId, StringComparison.OrdinalIgnoreCase);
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
        if (leftPath is null || rightPath is null)
        {
            return false;
        }

        if (string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var leftLeaf = WorkspaceLeaf(leftPath);
        var rightLeaf = WorkspaceLeaf(rightPath);
        if (leftLeaf.Length < 3 || !leftLeaf.Equals(rightLeaf, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var leftBare = !leftPath.Contains('\\') && !leftPath.Contains('/');
        var rightBare = !rightPath.Contains('\\') && !rightPath.Contains('/');
        return leftBare != rightBare;
    }

    private static string WorkspaceLeaf(string path)
    {
        var slash = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
        return slash >= 0 ? path[(slash + 1)..] : path;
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

    /// <summary>用新事件覆盖一张已有卡片。running 被翻成终态后，清掉同任务残留的旧 running。</summary>
    private void ReplaceMerged(int index, AgentTaskEvent evt)
    {
        var wasRunning = _items[index].IsRunning;
        _items[index] = MergeEvent(_items[index], evt);
        if (wasRunning && !_items[index].IsRunning)
        {
            RemoveResidualRunning(index);
        }
    }

    /// <summary>
    /// 同窗口的 completed 落地后，清掉同来源、同 hostHwnd、没有工作区路径的旧 running。
    /// 这类卡片通常是窗口标题兜底（例如 “Grok Build 3.33.38”）。
    /// 载荷里带有有效 workspacePath 的 running 保持不动；时间戳晚于本次 completed 的也不动。
    /// </summary>
    private void RemoveWorkspaceLessRunningOnSameHost(AgentTaskEvent evt)
    {
        if (!string.Equals(evt.NormalizedKind, AgentTaskKind.Completed, StringComparison.Ordinal))
        {
            return;
        }

        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        if (host is null)
        {
            return;
        }

        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (!item.IsRunning || !SameSource(item, evt))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            if (itemHost is null || !string.Equals(itemHost, host, StringComparison.Ordinal))
            {
                continue;
            }

            if (WorkspacePath(item) is not null || item.Timestamp > evt.Timestamp)
            {
                continue;
            }

            _items.RemoveAt(i);
        }
    }

    /// <summary>
    /// 完成事件翻转一张 running 后，同来源、同 ContextKey 上还挂着的旧工具卡片一并去掉。
    /// 双方都有且不同的对话标题时保留，避免删掉同一工作区里的另一段会话。
    /// </summary>
    private void RemoveResidualRunning(int keptIndex)
    {
        var kept = _items[keptIndex];
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (i == keptIndex)
            {
                continue;
            }

            var item = _items[i];
            if (!item.IsRunning
                || !string.Equals(item.SourceId, kept.SourceId, StringComparison.Ordinal)
                || !string.Equals(item.ContextKey, kept.ContextKey, StringComparison.Ordinal))
            {
                continue;
            }

            var residualTitle = ReadPayload(item, AgentTaskEvent.ConversationTitleKey);
            var keptTitle = ReadPayload(kept, AgentTaskEvent.ConversationTitleKey);
            if (residualTitle is not null
                && (keptTitle is null || !residualTitle.Equals(keptTitle, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _items.RemoveAt(i);
        }
    }

    /// <summary>
    /// ContextKey 对不上时，用同一扇窗口上的 running 卡片接住工具心跳。
    /// 双方都有且不同的对话标题时不合并。
    /// </summary>
    private int FindSameWindowRunningIndex(AgentTaskEvent evt)
    {
        var host = ReadPayload(evt, AgentTaskEvent.HostHwndKey);
        if (host is null)
        {
            return -1;
        }

        var toolOnly = ReadPayload(evt, AgentTaskEvent.ToolActionKey) is not null
            && WorkspacePath(evt) is null;
        var noTitle = !HasRealTitle(evt);
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsRunning
                || !string.Equals(item.SourceId, evt.SourceId, StringComparison.Ordinal)
                || !ConversationTitlesCompatible(item, evt))
            {
                continue;
            }

            var itemHost = ReadPayload(item, AgentTaskEvent.HostHwndKey);
            if (itemHost is null || !string.Equals(itemHost, host, StringComparison.Ordinal))
            {
                continue;
            }

            if (!SameWorkspace(item, evt) && !toolOnly && !noTitle)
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

    /// <summary>带工具动作、又没有工作区的 running。对不上现有窗口时不能单独上岛。</summary>
    private static bool IsUnanchoredToolHeartbeat(AgentTaskEvent evt)
    {
        return evt.IsRunning
            && ReadPayload(evt, AgentTaskEvent.ToolActionKey) is not null
            && WorkspacePath(evt) is null;
    }

    /// <summary>
    /// 找到同 <c>SourceId + ContextKey</c> 的最近一条 running 卡片。
    /// 双方对话标题都有且不同时跳过。
    /// </summary>
    private int FindLatestRunningIndex(AgentTaskEvent evt)
    {
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsRunning
                || !string.Equals(item.SourceId, evt.SourceId, StringComparison.Ordinal)
                || !string.Equals(item.ContextKey, evt.ContextKey, StringComparison.Ordinal)
                || !ConversationTitlesCompatible(item, evt))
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
