using System.Globalization;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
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
    private readonly bool _diagnostics;
    private readonly List<AgentTaskEvent> _items = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TaskQueueEngine(
        IQueueStore store,
        TimeSpan? debounceWindow = null,
        Func<DateTimeOffset>? clock = null,
        bool diagnostics = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (debounceWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceWindow));
        }

        _store = store;
        _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        // 默认关闭：[queue] 诊断日志会写真实 LocalAppData，单元测试必须零污染。
        // 生产环境由 App 侧按 rules.EnableDiagnosticsLog 显式开启。
        _diagnostics = diagnostics;
    }

    public TaskQueueEngine(IQueueStore store, RulesConfig rules, Func<DateTimeOffset>? clock = null)
        : this(
            store,
            TimeSpan.FromMilliseconds(RequireRules(rules).DebounceMilliseconds),
            clock,
            RequireRules(rules).EnableDiagnosticsLog)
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
        AgentTaskEvent? target;
        try
        {
            target = _items.Find(item => item.EventId == eventId);
            if (target is null)
            {
                LogQueueAction("dismiss-miss", eventId, null, null, removed: 0);
                return;
            }

            snapshot = await CommitAsync(
                () => _items.RemoveAll(item => item.EventId == eventId),
                ct).ConfigureAwait(false);
            LogQueueAction("dismissed", target.EventId, target.SourceId, target.NormalizedKind, removed: 1);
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

            var removed = _items.Count;
            snapshot = await CommitAsync(() => _items.Clear(), ct).ConfigureAwait(false);
            LogQueueAction("cleared", null, null, null, removed);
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

            var removed = 0;
            snapshot = await CommitAsync(
                () => removed = _items.RemoveAll(item => IsStaleRunning(item, now, maxAge)),
                ct).ConfigureAwait(false);
            LogQueueAction("pruned", null, null, AgentTaskKind.Running, removed);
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
        var before = _items.Count;
        var runningBefore = CountRunning();

        MergeIncoming(evt);
        RemoveWorkspaceLessRunningOnSameHost(evt);

        // [queue] 诊断：每次入队都记一行，直接看出这条事件被"新增/更新/丢弃"了。
        LogQueue(evt, before, runningBefore);
    }

    private int CountRunning()
    {
        var count = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].IsRunning)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// 输出一行 <c>[queue]</c> 诊断：eventId / sourceId / contextKey / kind / action /
    /// reason / 变更后队列计数。
    /// <para>
    /// action 的判定基于"入队前后计数与是否命中同一 eventId"：
    /// <list type="bullet">
    ///   <item><c>added</c>：队列变长；</item>
    ///   <item><c>updated</c>/<c>resumed</c>/<c>absorbed</c>：队列长度不变（被合并）；</item>
    ///   <item><c>dropped</c>：队列长度不变且该 eventId 不在队列里（被拦截丢弃）。</item>
    /// </list>
    /// </para>
    /// </summary>
    private void LogQueue(AgentTaskEvent evt, int before, int runningBefore)
    {
        try
        {
            var after = _items.Count;
            var runningAfter = CountRunning();
            var completedAfter = after - runningAfter;

            string action;
            if (after > before)
            {
                action = "added";
            }
            else if (after < before)
            {
                action = "absorbed";
            }
            else
            {
                // 长度不变：要么并进了某张已有卡，要么被丢弃。
                var present = _items.Exists(item => item.EventId == evt.EventId);
                if (!present)
                {
                    action = "dropped";
                }
                else
                {
                    // 同一 ContextKey 上 running 数量变化 → resumed（completed 被翻回 running）。
                    action = evt.IsRunning && runningAfter > runningBefore ? "resumed" : "updated";
                }
            }

            DiagnosticLog.Write(
                "queue",
                "eventId=" + evt.EventId
                + " sourceId=" + evt.SourceId
                + " contextKey=" + Truncate(evt.ContextKey, 40)
                + " kind=" + evt.NormalizedKind
                + " action=" + action
                + " reason=" + (action == "dropped" ? "heartbeat-or-fallback" : "-")
                + " running=" + runningAfter.ToString(CultureInfo.InvariantCulture)
                + " completed=" + completedAfter.ToString(CultureInfo.InvariantCulture),
                _diagnostics);
        }
        catch (Exception)
        {
            // 诊断日志绝不能影响队列本身。
        }
    }

    private void LogQueueAction(string action, string? eventId, string? sourceId, string? kind, int removed)
    {
        if (!_diagnostics)
        {
            return;
        }

        try
        {
            var runningAfter = CountRunning();
            var completedAfter = _items.Count - runningAfter;
            DiagnosticLog.Write(
                "queue",
                "eventId=" + (string.IsNullOrWhiteSpace(eventId) ? "-" : eventId)
                + " sourceId=" + (string.IsNullOrWhiteSpace(sourceId) ? "-" : sourceId)
                + " kind=" + (string.IsNullOrWhiteSpace(kind) ? "-" : kind)
                + " action=" + action
                + " removed=" + removed.ToString(CultureInfo.InvariantCulture)
                + " running=" + runningAfter.ToString(CultureInfo.InvariantCulture)
                + " completed=" + completedAfter.ToString(CultureInfo.InvariantCulture),
                _diagnostics);
        }
        catch (Exception)
        {
            // 诊断日志绝不能影响队列本身。
        }
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "-";
        }

        var text = value.Trim();
        return text.Length <= max ? text : text[..max] + "…";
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
            // 同一会话/工作区已经有一张 completed 卡时，任务重新执行不该让旧"完成"卡继续挂着。
            // 这一步必须在心跳拦截之前：同会话续跑的 running 往往没有 workspacePath
            // （Cursor 的 preToolUse 载荷缺 workspace_roots），若先走心跳拦截会被当成
            // 无锚点心跳丢弃，旧 completed 反而留在岛上。
            if (TryResumeSupersededCompleted(evt))
            {
                return;
            }

            // 反向吞并：带 workspacePath 的真任务到达时，把先前抢跑的无 workspace 裸卡吞掉。
            // 日志实证：无 workspace 的裸心跳可能比带 workspace 的真任务早 3 秒到达，
            // 那时队列里还没有活跃 running，正向拦截无从生效，只能靠这里回收。
            AbsorbWorkspaceLessRunning(evt);

            // 工具心跳没有工作区，又对不上现有窗口时，不另起一张无工程名的卡片。
            if (IsUnanchoredToolHeartbeat(evt))
            {
                // 优先并回同源唯一的活跃 running：把时间戳刷新到本次心跳，
                // 既维持 TTL 不过期，也不新增卡片。确实无卡可并时才丢弃。
                TryRefreshSingleActiveRunning(evt);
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

    /// <summary>
    /// 把无工作区的心跳并回同源<b>唯一</b>的活跃 running 卡片，只刷新时间戳。
    /// <para>
    /// 之所以要求"唯一"：同源有多张 running 时无法判断这条裸心跳属于哪一张，
    /// 随便挑一张会把另一条任务的存活时间续上，掩盖真正的僵尸卡。
    /// 此时宁可丢弃这条心跳（它本身不携带任何可用于区分的信息）。
    /// </para>
    /// </summary>
    /// <returns>确实刷新了某张卡片时返回 <c>true</c>。</returns>
    private bool TryRefreshSingleActiveRunning(AgentTaskEvent evt)
    {
        var index = -1;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (!item.IsRunning || !SameSource(item, evt))
            {
                continue;
            }

            if (index >= 0)
            {
                // 不止一张：无法判定归属，放弃。
                return false;
            }

            index = i;
        }

        if (index < 0 || evt.Timestamp < _items[index].Timestamp)
        {
            return false;
        }

        var existing = _items[index];
        _items[index] = existing with
        {
            Timestamp = evt.Timestamp,
            // 只刷新时间戳与工具副标题，身份字段（EventId / ContextKey / Title）保持原样，
            // 否则一张已经显示工程名的卡片会被裸心跳改成窗口兜底标题。
            Subtitle = string.IsNullOrWhiteSpace(evt.Subtitle) ? existing.Subtitle : evt.Subtitle
        };
        return true;
    }

    /// <summary>
    /// 新的 running 命中"同一件事"的旧 completed 卡时，把它原地翻转回 running。
    /// <para>
    /// 为什么是原地翻转而不是"删旧建新"：原地翻转能保住原卡片的 <c>EventId</c>、
    /// 路由与对话标题（这些是点击跳转的依据），也让卡片在列表里位置不跳变。
    /// </para>
    /// <para>
    /// 判定"同一件事"见 <see cref="IsSameTaskIdentity"/>；若双方对话标题都有且不同，
    /// 说明是同一工作区里的并行会话，<b>不</b>翻转。
    /// </para>
    /// </summary>
    /// <returns>确实翻转了某张卡片时返回 <c>true</c>。</returns>
    private bool TryResumeSupersededCompleted(AgentTaskEvent evt)
    {
        var index = -1;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.IsRunning || item.IsActionRequired || !SameSource(item, evt))
            {
                continue;
            }

            if (!ConversationTitlesCompatible(item, evt) || !IsSameTaskIdentity(item, evt))
            {
                continue;
            }

            if (index < 0 || item.Timestamp >= best)
            {
                best = item.Timestamp;
                index = i;
            }
        }

        if (index < 0 || evt.Timestamp < _items[index].Timestamp)
        {
            return false;
        }

        var existing = _items[index];
        var payload = new Dictionary<string, string>(existing.RoutePayload, StringComparer.Ordinal);
        foreach (var pair in evt.RoutePayload)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                payload[pair.Key] = pair.Value;
            }
        }

        _items[index] = existing with
        {
            // 身份字段沿用原卡片：EventId / ContextKey / Title 不因一次心跳而改变。
            Kind = AgentTaskKind.Running,
            State = AgentTaskState.Running,
            Subtitle = string.IsNullOrWhiteSpace(evt.Subtitle) ? existing.Subtitle : evt.Subtitle,
            Timestamp = evt.Timestamp,
            RoutePayload = payload
        };
        return true;
    }

    /// <summary>
    /// 任务身份判定：会话 ID 相同、或工作区相同、或对话标题相同，任一成立即可。
    /// 只比较稳定字段（会话 ID / 工作区 / 对话标题），不比较工具动作与副标题。
    /// </summary>
    private static bool IsSameTaskIdentity(AgentTaskEvent left, AgentTaskEvent right)
    {
        // ① 会话 ID：副标题在 running 心跳里是"工具调用: X"，因此只认真正的会话标识。
        if (IsSessionIdentity(left.Subtitle) && IsSessionIdentity(right.Subtitle)
            && string.Equals(left.Subtitle, right.Subtitle, StringComparison.Ordinal))
        {
            return true;
        }

        // ② 工作区：同一工程目录。
        var leftPath = WorkspacePath(left);
        var rightPath = WorkspacePath(right);
        if (leftPath is not null && rightPath is not null
            && string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // ③ ContextKey 相同（工作区或会话的规范化身份）。
        if (!string.IsNullOrWhiteSpace(left.ContextKey)
            && string.Equals(left.ContextKey, right.ContextKey, StringComparison.Ordinal))
        {
            return true;
        }

        // ④ 对话标题相同。
        var leftTitle = ReadPayload(left, AgentTaskEvent.ConversationTitleKey);
        var rightTitle = ReadPayload(right, AgentTaskEvent.ConversationTitleKey);
        return leftTitle is not null
            && rightTitle is not null
            && string.Equals(leftTitle, rightTitle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 副标题是否是真实会话标识（UUID / composer_id 一类），而不是「工具调用: X」这种动作描述。
    /// 用于避免把工具心跳的副标题误当成会话身份。
    /// </summary>
    private static bool IsSessionIdentity(string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(subtitle))
        {
            return false;
        }

        var text = subtitle.Trim();
        if (text.Contains(':', StringComparison.Ordinal) || text.Contains('：', StringComparison.Ordinal))
        {
            return false;
        }

        // UUID 形态（含连字符的 32+ 位十六进制）或其它稳定 ID 都算会话标识。
        return text.Length >= 8;
    }

    /// <summary>
    /// 用新事件覆盖一张已有卡片。running 被翻成终态后，清掉同任务残留的旧 running。
    /// </summary>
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

    /// <summary>
    /// 没有工作区的 running 是否应被拦下（不单独建卡）。
    /// <para>
    /// 两类判定，语义不同，不能混为一谈：
    /// <list type="number">
    ///   <item><b>带工具动作的心跳</b>（<c>工具调用: X</c>）：只要没有工作区就拦。
    ///     它天然只是"某一步工具在跑"，本身不携带任务身份；即便队列里还没有卡片，
    ///     也不该凭一条工具心跳在岛上立出无名卡（既有契约
    ///     <c>ToolHeartbeat_WithoutWorkspaceOrExistingWindow_IsDropped</c> 锁定此行为）。</item>
    ///   <item><b>不带工具动作的裸心跳</b>：只有当队列里已存在同源活跃 running 时才拦。
    ///     没有可锚定的卡片时，这条 running 就是用户真正在做的那件事，必须照常建卡
    ///     （否则会把正常任务整条吞掉）。</item>
    /// </list>
    /// 裸心跳在"已有同源 running"前提下，再按以下任一特征认定为无信息量：
    /// 标题是兜底文案；或标题与对话标题逐字相同——<c>--emit</c> 只在"拿不到用户提示词、
    /// 标题由窗口兜底"时才会把同一个字符串写进两处，这正是
    /// <c>Grok Build 3.33.38</c> 那类孪生卡的来源。
    /// </para>
    /// </summary>
    private bool IsUnanchoredToolHeartbeat(AgentTaskEvent evt)
    {
        if (!evt.IsRunning || WorkspacePath(evt) is not null)
        {
            return false;
        }

        // ① 带工具动作：无工作区即拦，与是否有既有卡片无关。
        if (ReadPayload(evt, AgentTaskEvent.ToolActionKey) is not null)
        {
            return true;
        }

        // ② 裸心跳：没有同源活跃 running 可锚定时，这是新的真实任务，放行。
        if (!HasActiveRunningFromSameSource(evt))
        {
            return false;
        }

        // ③ 已有同源 running，再判断这条是否只是无信息量的窗口兜底心跳。
        return IsWindowFallbackTitled(evt);
    }

    /// <summary>
    /// 反向吞并：带 <c>workspacePath</c> 的真任务到达时，回收同源下先前抢跑的"无 workspace 裸卡"。
    /// <para>
    /// 为什么需要它：正向拦截（<see cref="IsUnanchoredToolHeartbeat"/>）只在"已有同源活跃 running"
    /// 时才生效。实测日志里 10:33:43 的无 workspace 裸心跳比 10:33:46 的带 workspace 真任务
    /// <b>早 3 秒</b>到达，那一刻队列是空的，正向拦截无从下手，裸卡已经上岛；
    /// 3 秒后真任务到达若只做"新增"，就会与那张裸卡并存。
    /// </para>
    /// <para>
    /// 只吞并满足全部条件的卡片，避免误伤并行的另一件事：
    /// <list type="bullet">
    ///   <item>同来源；</item>
    ///   <item>处于 running；</item>
    ///   <item>没有 <c>workspacePath</c>；</item>
    ///   <item>不是用户真实任务的载体——即标题是兜底文案，或标题与对话标题逐字相同
    ///     （窗口兜底标题的特征，见 <see cref="IsWindowFallbackTitled"/>）；</item>
    ///   <item>时间戳不晚于本次真任务（晚到的裸卡交给正向逻辑处理）。</item>
    /// </list>
    /// 并行会话的真任务一定带 workspacePath，因此不会被这里吞掉。
    /// </para>
    /// </summary>
    private void AbsorbWorkspaceLessRunning(AgentTaskEvent evt)
    {
        // 只有带 workspacePath 的真任务才具备"吞并"资格。
        if (WorkspacePath(evt) is null)
        {
            return;
        }

        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            if (!item.IsRunning
                || !SameSource(item, evt)
                || WorkspacePath(item) is not null
                || item.Timestamp > evt.Timestamp)
            {
                continue;
            }

            if (!IsWindowFallbackTitled(item))
            {
                continue;
            }

            _items.RemoveAt(i);
        }
    }

    /// <summary>
    /// 卡片标题是否只是"窗口兜底标题"——即它并不代表用户真实任务。
    /// <para>
    /// 两种特征：标题是已知兜底文案；或标题与对话标题逐字相同。
    /// 后者来自 <c>--emit</c> 的行为：拿不到用户提示词时，它会把 <c>--title</c>
    /// （含窗口标题兜底值）同时写进 Title 与 conversationTitle。
    /// </para>
    /// </summary>
    private static bool IsWindowFallbackTitled(AgentTaskEvent evt)
    {
        if (AgentTaskEvent.IsKnownFallbackTitle(evt.Title)
            || evt.RoutePayload.ContainsKey(AgentTaskEvent.TitleFallbackKey))
        {
            return true;
        }

        var conversation = ReadPayload(evt, AgentTaskEvent.ConversationTitleKey);
        return conversation is not null
            && string.Equals(conversation, evt.Title?.Trim(), StringComparison.Ordinal);
    }

    /// <summary>队列里是否已有同源的活跃 running 卡片。</summary>
    private bool HasActiveRunningFromSameSource(AgentTaskEvent evt)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].IsRunning && SameSource(_items[i], evt))
            {
                return true;
            }
        }

        return false;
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
