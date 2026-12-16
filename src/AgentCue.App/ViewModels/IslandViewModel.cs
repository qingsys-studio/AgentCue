using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using AgentCue.App.Services;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Routers;

namespace AgentCue.App.ViewModels;

public enum IslandVisualState
{
    Idle,
    Pill,
    Expanded
}

public sealed class IslandNotificationEventArgs : EventArgs
{
    public IslandNotificationEventArgs(string title, string message)
    {
        Title = title;
        Message = message;
    }

    public string Title { get; }

    public string Message { get; }
}

public sealed class IslandViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TaskQueueEngine _engine;
    private readonly Dispatcher _dispatcher;
    private readonly TaskRouter? _router;
    private readonly Func<AgentTaskEvent, Task> _route;
    private readonly LocalizationService _l10n;
    private readonly ISessionNavigator? _sessions;
    private int _mockSequence;
    private IslandVisualState _visualState = IslandVisualState.Idle;
    private int _pendingCount;
    private string _latestTitle = string.Empty;
    private string _latestSourceId = string.Empty;
    private string _latestChannelLabel = string.Empty;
    private bool _latestIsActionRequired;
    private bool _hasRunning;
    private bool _hasCompleted;
    private int _runningCount;
    private int _actionCount;
    private int _readyCount;
    private string _collapsedVisualState = CollapsedIdle;
    private string _pillCaption = string.Empty;
    private string _headerText;
    private string _badgeText = "0";
    private bool _isDragging;
    private int _languageRevision;
    private IReadOnlyList<AgentTaskEvent> _lastSnapshot = [];

    public IslandViewModel(
        TaskQueueEngine engine,
        Dispatcher dispatcher,
        TaskRouter? router = null,
        Func<AgentTaskEvent, Task>? route = null,
        LocalizationService? localization = null,
        ISessionNavigator? sessionNavigator = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _engine = engine;
        _dispatcher = dispatcher;
        _router = router;
        _route = route ?? DefaultRouteAsync;
        _l10n = localization ?? LocalizationService.Current;
        _sessions = sessionNavigator;
        _headerText = _l10n.Format("Island.Header", 0);
        Tasks = new ObservableCollection<AgentTaskEvent>();
        ToggleExpandCommand = new RelayCommand(_ => ToggleExpand());
        ClearAllCommand = new RelayCommand(_ => _ = ClearAllAsync());
        SelectTaskCommand = new RelayCommand(parameter => _ = SelectTaskAsync(parameter as string ?? string.Empty));
        DismissTaskCommand = new RelayCommand(parameter => _ = DismissTaskAsync(parameter as string ?? string.Empty));
        _engine.QueueChanged += OnQueueChanged;
        _l10n.LanguageChanged += OnLanguageChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<IslandNotificationEventArgs>? NotificationRaised;

    public ObservableCollection<AgentTaskEvent> Tasks { get; }

    public ICommand ToggleExpandCommand { get; }

    public ICommand ClearAllCommand { get; }

    public ICommand SelectTaskCommand { get; }

    public ICommand DismissTaskCommand { get; }

    public IslandVisualState VisualState
    {
        get => _visualState;
        private set => SetVisualState(value);
    }

    public int PendingCount
    {
        get => _pendingCount;
        private set
        {
            if (SetField(ref _pendingCount, value))
            {
                HeaderText = _l10n.Format("Island.Header", value);
                BadgeText = value > 99 ? "99+" : value.ToString();

                // 胶囊动效只在有任务时运行；空闲态必须静默。
                OnPropertyChanged(nameof(IsPillActive));
                OnPropertyChanged(nameof(IsQueueEmpty));
                OnPropertyChanged(nameof(HasPendingTasks));
            }
        }
    }

    /// <summary>展开面板中所有静态文案（随语言切换即时刷新）。</summary>
    public string ClearAllLabel => _l10n.Get("Island.ClearAll");

    public string DismissLabel => _l10n.Get("Island.Dismiss");

    public string IdleHint => _l10n.Get("Island.IdleHint");

    public string PillHint => _l10n.Get("Island.PillHint");

    /// <summary>空队列展开气泡的主文案。</summary>
    public string EmptyTitle => _l10n.Get("Island.EmptyTitle");

    /// <summary>空队列展开气泡的副提示。</summary>
    public string EmptyHint => _l10n.Get("Island.EmptyHint");

    public string CardDefaultSubtitle => _l10n.Get("Island.CardDefaultSubtitle");

    /// <summary>待确认卡片角标文案（"等待确认" / "Action Required"）。</summary>
    public string ActionRequiredBadge => _l10n.Get("State.ActionRequired");

    /// <summary>执行中卡片角标文案（"执行中" / "Running"）。</summary>
    public string RunningBadge => _l10n.Get("State.Running");

    /// <summary>收起态空闲语义。优先级低于另外三种任务态。</summary>
    public const string CollapsedIdle = "idle";

    public string LatestTitle
    {
        get => _latestTitle;
        private set => SetField(ref _latestTitle, value);
    }

    public string LatestSourceId
    {
        get => _latestSourceId;
        private set => SetField(ref _latestSourceId, value);
    }

    public string LatestChannelLabel
    {
        get => _latestChannelLabel;
        private set => SetField(ref _latestChannelLabel, value);
    }

    /// <summary>
    /// 队列内是否<em>存在任一</em>待确认项。收起成悬浮条时据此把徽标染成琥珀色：
    /// 只看"最新一条"会漏判——最新是完成、次新是等确认时，用户看不到任何提示。
    /// </summary>
    public bool LatestIsActionRequired
    {
        get => _latestIsActionRequired;
        private set => SetField(ref _latestIsActionRequired, value);
    }

    /// <summary>
    /// 与 <see cref="LatestIsActionRequired"/> 同义的语义化别名，供 XAML 绑定使用。
    /// 队列内只要有一条 <c>action-required</c> 就为 <c>true</c>。
    /// </summary>
    public bool HasActionRequired => _latestIsActionRequired;

    /// <summary>队列里是否存在已完成（既非待确认、也非执行中）的卡片。</summary>
    public bool HasCompleted => _hasCompleted;

    /// <summary>队列里是否存在仍在执行的卡片。</summary>
    public bool HasRunning => _hasRunning;

    /// <summary>执行中卡片数量。</summary>
    public int RunningCount => _runningCount;

    /// <summary>等待确认卡片数量。</summary>
    public int ActionRequiredCount => _actionCount;

    /// <summary>已完成（非待确认、非执行中）卡片数量。</summary>
    public int ReadyCount => _readyCount;

    /// <summary>
    /// 收起态综合语义。优先级：ActionRequired &gt; Completed &gt; Running &gt; Idle。
    /// </summary>
    public string CollapsedVisualState => _collapsedVisualState;

    /// <summary>
    /// 收起态胶囊主文案。一条任务时显示该任务标题；两条及以上只显示数量大于 0 的状态分段。
    /// </summary>
    public string PillCaption => _pillCaption;

    /// <summary>
    /// 收起态胶囊的驱动状态，与 <see cref="CollapsedVisualState"/> 一致；
    /// 空闲时回落到 completed，避免隐藏胶囊绑到空字符串。
    /// </summary>
    public string PillStatusKind => _collapsedVisualState == CollapsedIdle
        ? AgentTaskKind.Completed
        : _collapsedVisualState;

    /// <summary>胶囊动效是否应当运行：只有确实有任务时才呼吸，空闲态不打扰。</summary>
    public bool IsPillActive => _pendingCount > 0;

    /// <summary>队列是否为空。空队列悬浮展开时展示空状态，而不是挡住悬浮。</summary>
    public bool IsQueueEmpty => _pendingCount <= 0;

    /// <summary>队列里是否还有待处理卡片。</summary>
    public bool HasPendingTasks => _pendingCount > 0;

    /// <summary>
    /// 语言修订号。每次 <see cref="ApplyLocalizedText"/> 都递增并通知，
    /// 让收起态胶囊不必等展开/收起才重新求值。
    /// </summary>
    public int LanguageRevision => _languageRevision;

    /// <summary>正在拖动窗口。为真时鼠标离开也不收起，直到左键松开。</summary>
    public bool IsDragging
    {
        get => _isDragging;
        set => SetField(ref _isDragging, value);
    }

    public string HeaderText
    {
        get => _headerText;
        private set => SetField(ref _headerText, value);
    }

    public string BadgeText
    {
        get => _badgeText;
        private set => SetField(ref _badgeText, value);
    }

    public bool IsIdle => VisualState == IslandVisualState.Idle;

    public bool IsPill => VisualState == IslandVisualState.Pill;

    public bool IsExpanded => VisualState == IslandVisualState.Expanded;

    public static IslandVisualState AfterQueueChanged(IslandVisualState current, int queueCount)
    {
        if (queueCount <= 0)
        {
            // 悬浮展开的空气泡要保持，直到鼠标离开；其它收起态回到静息条。
            return current == IslandVisualState.Expanded
                ? IslandVisualState.Expanded
                : IslandVisualState.Idle;
        }

        return current == IslandVisualState.Idle ? IslandVisualState.Pill : current;
    }

    public static IslandVisualState Toggle(IslandVisualState current)
    {
        return current switch
        {
            IslandVisualState.Pill => IslandVisualState.Expanded,
            IslandVisualState.Expanded => IslandVisualState.Pill,
            _ => current
        };
    }

    public static IslandVisualState Collapse(IslandVisualState current)
    {
        return current == IslandVisualState.Expanded ? IslandVisualState.Pill : current;
    }

    public static string ChannelLabel(string? sourceId)
    {
        return (sourceId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "cursor" => "Cursor",
            "antigravity" => "Antigravity",
            "cli" => "CLI",
            "web" => "Web",
            "" => string.Empty,
            var other => other
        };
    }

    public void Sync(IReadOnlyList<AgentTaskEvent> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (_dispatcher.CheckAccess())
        {
            ApplySnapshot(items);
            return;
        }

        _dispatcher.Invoke(() => ApplySnapshot(items));
    }

    public void ToggleExpand()
    {
        if (PendingCount <= 0)
        {
            return;
        }

        VisualState = Toggle(VisualState);
    }

    public void CollapseToPill()
    {
        VisualState = Collapse(VisualState);
    }

    /// <summary>悬浮展开。队列为空时同样展开，用来展示空状态气泡。</summary>
    public void ExpandFromHover()
    {
        VisualState = IslandVisualState.Expanded;
    }

    /// <summary>
    /// 悬浮离开后收起。拖动过程中保持展开；队列为空时回到静息条，否则回到胶囊。
    /// </summary>
    public void CollapseFromHover()
    {
        if (_isDragging)
        {
            return;
        }

        VisualState = _pendingCount <= 0 ? IslandVisualState.Idle : IslandVisualState.Pill;
    }

    public async Task SelectTaskAsync(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            return;
        }

        var task = Tasks.FirstOrDefault(item => item.EventId == eventId);
        if (task is null)
        {
            return;
        }

        // 以点击当下的语义为准：执行中、等待确认只负责唤醒窗口，卡片继续留在队列。
        // 只有已完成卡片在跳转尝试结束后出队。激活成功或失败都不改变这条规则。
        var dismissAfterRoute = string.Equals(
            task.NormalizedKind,
            AgentTaskKind.Completed,
            StringComparison.Ordinal);

        await _route(task).ConfigureAwait(true);
        if (!dismissAfterRoute)
        {
            return;
        }

        await _engine.DismissAsync(task.EventId).ConfigureAwait(true);
    }

    /// <summary>
    /// 用户在同一前台窗口停留满防抖时间。只自动清掉已读的 completed 卡片。
    /// </summary>
    public async Task OnForegroundDwelledAsync(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var matched = _engine.GetSnapshot().Where(item => OwnsHwnd(item, hwnd)).ToList();
        if (matched.Count == 0)
        {
            return;
        }

        if (matched.Count == 1)
        {
            var only = matched[0];
            if (string.Equals(only.NormalizedKind, AgentTaskKind.Completed, StringComparison.Ordinal))
            {
                await _engine.DismissAsync(only.EventId).ConfigureAwait(true);
            }

            return;
        }

        string? active = null;
        if (_sessions is not null)
        {
            try
            {
                active = _sessions.TryGetActiveSessionTitle(hwnd);
            }
            catch (Exception)
            {
                active = null;
            }
        }

        if (string.IsNullOrWhiteSpace(active))
        {
            return;
        }

        var hits = matched
            .Where(item => string.Equals(item.NormalizedKind, AgentTaskKind.Completed, StringComparison.Ordinal))
            .Where(item => SessionTitleMatches(item, active))
            .ToList();
        if (hits.Count != 1)
        {
            return;
        }

        await _engine.DismissAsync(hits[0].EventId).ConfigureAwait(true);
    }

    private static bool OwnsHwnd(AgentTaskEvent evt, IntPtr hwnd)
    {
        return HwndEquals(evt, AgentTaskEvent.HostHwndKey, hwnd)
            || HwndEquals(evt, "hwnd", hwnd);
    }

    private static bool HwndEquals(AgentTaskEvent evt, string key, IntPtr hwnd)
    {
        return evt.RoutePayload.TryGetValue(key, out var text)
            && HwndWindowActivator.TryParseHwnd(text, out var parsed)
            && parsed == hwnd;
    }

    private static bool SessionTitleMatches(AgentTaskEvent evt, string active)
    {
        var activeText = active.Trim();
        if (evt.RoutePayload.TryGetValue(AgentTaskEvent.ConversationTitleKey, out var conversation)
            && TitlesOverlap(conversation, activeText))
        {
            return true;
        }

        return TitlesOverlap(evt.Title, activeText);
    }

    private static bool TitlesOverlap(string? candidate, string active)
    {
        if (string.IsNullOrWhiteSpace(candidate) || active.Length < 2)
        {
            return false;
        }

        var text = candidate.Trim();
        if (text.Length < 2)
        {
            return false;
        }

        return text.StartsWith(active, StringComparison.OrdinalIgnoreCase)
            || active.StartsWith(text, StringComparison.OrdinalIgnoreCase)
            || text.Contains(active, StringComparison.OrdinalIgnoreCase)
            || active.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    public Task DismissTaskAsync(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            return Task.CompletedTask;
        }

        return _engine.DismissAsync(eventId);
    }

    public Task ClearAllAsync()
    {
        return _engine.ClearAllAsync();
    }

    public Task EnqueueMockTaskAsync(string sourceId)
    {
        var normalized = (sourceId ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            normalized = "test";
        }

        var sequence = Interlocked.Increment(ref _mockSequence);
        var task = new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            normalized,
            $"{normalized}:{Guid.NewGuid():N}",
            $"测试提醒 #{sequence}",
            "AgentCue 本地验证",
            AgentTaskState.Completed,
            DateTimeOffset.Now,
            "app-window",
            new Dictionary<string, string>
            {
                ["source"] = normalized,
                ["mock"] = "true"
            });

        return _engine.EnqueueEventAsync(task);
    }

    /// <summary>新手引导使用的本地演示卡片，不经过任何外部钩子。</summary>
    public Task EnqueueDemoCardAsync()
    {
        var sequence = Interlocked.Increment(ref _mockSequence);
        var task = new AgentTaskEvent(
            Guid.NewGuid().ToString("N"),
            "demo",
            "onboarding:" + Guid.NewGuid().ToString("N"),
            _l10n.Format("Onboarding.DemoTitle", sequence),
            _l10n.Get("Onboarding.DemoSubtitle"),
            AgentTaskState.Completed,
            DateTimeOffset.Now,
            "app-window",
            new Dictionary<string, string>
            {
                ["source"] = "demo",
                ["mock"] = "true"
            });

        return _engine.EnqueueEventAsync(task);
    }

    /// <summary>
    /// 收起态优先级：有待确认最优先，其次已完成，再次执行中，队列为空则空闲。
    /// </summary>
    public static string ResolveCollapsedVisualState(
        bool hasActionRequired,
        bool hasCompleted,
        bool hasRunning,
        int count)
    {
        if (count <= 0)
        {
            return CollapsedIdle;
        }

        if (hasActionRequired)
        {
            return AgentTaskKind.ActionRequired;
        }

        if (hasCompleted)
        {
            return AgentTaskKind.Completed;
        }

        if (hasRunning)
        {
            return AgentTaskKind.Running;
        }

        return CollapsedIdle;
    }

    public void Dispose()
    {
        _engine.QueueChanged -= OnQueueChanged;
        _l10n.LanguageChanged -= OnLanguageChanged;
    }

    /// <summary>语言切换：刷新自身全部文案并通知界面重建绑定。</summary>
    private void OnLanguageChanged()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(ApplyLocalizedText));
            return;
        }

        ApplyLocalizedText();
    }

    private void ApplyLocalizedText()
    {
        // 用最近一次原始快照重建集合：已知兜底标题换成当前语言，真实标题原样保留。
        // 收起态文案在这里一并通知，不依赖展开动作才重新求值。
        var snapshot = _lastSnapshot;
        HeaderText = _l10n.Format("Island.Header", PendingCount);
        OnPropertyChanged(nameof(ClearAllLabel));
        OnPropertyChanged(nameof(DismissLabel));
        OnPropertyChanged(nameof(IdleHint));
        OnPropertyChanged(nameof(PillHint));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(CardDefaultSubtitle));
        OnPropertyChanged(nameof(ActionRequiredBadge));
        OnPropertyChanged(nameof(RunningBadge));
        OnPropertyChanged(nameof(HasActionRequired));

        var latest = snapshot.Count == 0 ? null : snapshot.MaxBy(item => item.Timestamp);
        SetField(ref _latestTitle, latest is null ? string.Empty : LocalizeTitle(latest).Title, nameof(LatestTitle));
        RefreshPillCaption();

        Tasks.Clear();
        foreach (var item in OrderForDisplay(snapshot))
        {
            Tasks.Add(LocalizeTitle(item));
        }

        NotifyCollapsedChrome();
    }

    /// <summary>收起态胶囊用到的文本全部再通知一次，避免绑定停在旧语言。</summary>
    private void NotifyCollapsedChrome()
    {
        OnPropertyChanged(nameof(PillCaption));
        OnPropertyChanged(nameof(LatestTitle));
        OnPropertyChanged(nameof(LatestChannelLabel));
        OnPropertyChanged(nameof(LatestSourceId));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(IdleHint));
        OnPropertyChanged(nameof(PillHint));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyHint));
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(IsQueueEmpty));
        OnPropertyChanged(nameof(HasPendingTasks));
        _languageRevision++;
        OnPropertyChanged(nameof(LanguageRevision));
    }

    /// <summary>系统兜底标题换成当前语言；真实工程名或自定义提示词原样返回。</summary>
    private AgentTaskEvent LocalizeTitle(AgentTaskEvent evt)
    {
        var kind = evt.FallbackTitleKind;
        if (kind is null)
        {
            return evt;
        }

        var title = _l10n.FallbackTitleFor(kind);
        return string.Equals(evt.Title, title, StringComparison.Ordinal)
            ? evt
            : evt with { Title = title };
    }

    private async Task DefaultRouteAsync(AgentTaskEvent task)
    {
        if (_router is null || !_router.CanRoute(task.RouteType))
        {
            return;
        }

        var activated = await _router.ActivateAsync(task).ConfigureAwait(true);
        if (activated)
        {
            await TryPierceSessionAsync(task).ConfigureAwait(true);
        }

        // 出队由 SelectTaskAsync 按卡片状态决定。这里失败时只在窗口确实不存在时轻提示，
        // 不能把“没抢到前台”说成“已关闭”，更不能顺手删掉执行中卡片。
        if (!activated && IsTargetWindowClosed(task))
        {
            NotificationRaised?.Invoke(this, new IslandNotificationEventArgs(
                _l10n.Get("Balloon.AgentCue"),
                _l10n.Get("Island.TargetClosed")));
        }
    }

    /// <summary>
    /// 一级激活已经把宿主窗口置顶。这里再按对话指纹或工作区名切入标签，失败就停在宿主窗口上。
    /// </summary>
    private async Task TryPierceSessionAsync(AgentTaskEvent task)
    {
        if (_sessions is null)
        {
            return;
        }

        try
        {
            var request = SessionFocusRequest.FromEvent(
                task,
                HwndWindowActivator.IsLiveWindow,
                HwndWindowActivator.TryGetForegroundWindow);
            if (request is null)
            {
                return;
            }

            await _sessions.TryOpenSessionAsync(request).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 二级穿透失败时停留在已经置顶的宿主窗口。
        }
    }

    /// <summary>
    /// 载荷里的 hwnd 仍能通过 <c>IsWindow</c> 时，窗口还在，只是没被置前。
    /// 没有可用句柄、或句柄已经销毁时，才视为目标窗口已关闭。
    /// </summary>
    private static bool IsTargetWindowClosed(AgentTaskEvent task)
    {
        if (task.RoutePayload is not null
            && task.RoutePayload.TryGetValue("hwnd", out var text)
            && HwndWindowActivator.TryParseHwnd(text, out var hwnd))
        {
            return !HwndWindowActivator.IsLiveWindow(hwnd);
        }

        return true;
    }

    private void OnQueueChanged(object? sender, QueueChangedEventArgs e)
    {
        var snapshot = e.Items.ToArray();
        if (_dispatcher.CheckAccess())
        {
            ApplySnapshot(snapshot);
            return;
        }

        _ = _dispatcher.InvokeAsync(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(IReadOnlyList<AgentTaskEvent> items)
    {
        _lastSnapshot = items.ToArray();
        Tasks.Clear();
        foreach (var item in OrderForDisplay(items))
        {
            Tasks.Add(LocalizeTitle(item));
        }

        PendingCount = items.Count;
        var latest = items.Count == 0 ? null : items.MaxBy(item => item.Timestamp);
        LatestTitle = latest is null ? string.Empty : LocalizeTitle(latest).Title;
        LatestSourceId = latest?.SourceId ?? string.Empty;
        LatestChannelLabel = ChannelLabel(LatestSourceId);

        var hasActionRequired = items.Any(item => item.IsActionRequired);
        var hasRunning = items.Any(item => item.IsRunning);
        var hasCompleted = items.Any(item => !item.IsActionRequired && !item.IsRunning);
        var runningCount = items.Count(item => item.IsRunning);
        var actionCount = items.Count(item => item.IsActionRequired);
        var readyCount = items.Count(item => !item.IsActionRequired && !item.IsRunning);
        var collapsed = ResolveCollapsedVisualState(hasActionRequired, hasCompleted, hasRunning, items.Count);

        if (SetField(ref _latestIsActionRequired, hasActionRequired, nameof(LatestIsActionRequired)))
        {
            OnPropertyChanged(nameof(HasActionRequired));
        }

        SetField(ref _hasRunning, hasRunning, nameof(HasRunning));
        SetField(ref _hasCompleted, hasCompleted, nameof(HasCompleted));
        SetField(ref _runningCount, runningCount, nameof(RunningCount));
        SetField(ref _actionCount, actionCount, nameof(ActionRequiredCount));
        SetField(ref _readyCount, readyCount, nameof(ReadyCount));
        if (SetField(ref _collapsedVisualState, collapsed, nameof(CollapsedVisualState)))
        {
            OnPropertyChanged(nameof(PillStatusKind));
        }

        RefreshPillCaption();
        VisualState = AfterQueueChanged(VisualState, items.Count);
    }

    private static int DisplayRank(AgentTaskEvent item)
    {
        if (item.IsActionRequired)
        {
            return 0;
        }

        return item.IsRunning ? 2 : 1;
    }

    private static IEnumerable<AgentTaskEvent> OrderForDisplay(IReadOnlyList<AgentTaskEvent> items)
    {
        return items
            .OrderBy(DisplayRank)
            .ThenByDescending(item => item.Timestamp);
    }

    private void RefreshPillCaption()
    {
        var caption = _pendingCount >= 2 ? BuildCountSummary() : _latestTitle;
        SetField(ref _pillCaption, caption, nameof(PillCaption));
    }

    /// <summary>运行中、待确认、已完成里只拼接数量大于 0 的分段。</summary>
    private string BuildCountSummary()
    {
        var parts = new List<string>(3);
        if (_runningCount > 0)
        {
            parts.Add(_l10n.Format("Island.RunningSegment", _runningCount));
        }

        if (_actionCount > 0)
        {
            parts.Add(_l10n.Format("Island.ActionSegment", _actionCount));
        }

        if (_readyCount > 0)
        {
            parts.Add(_l10n.Format("Island.DoneSegment", _readyCount));
        }

        return string.Join(" · ", parts);
    }

    private void SetVisualState(IslandVisualState value)
    {
        if (!SetField(ref _visualState, value, nameof(VisualState)))
        {
            return;
        }

        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsPill));
        OnPropertyChanged(nameof(IsExpanded));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class RelayCommand : ICommand
    {
        private readonly Action<object?> _execute;

        public RelayCommand(Action<object?> execute)
        {
            _execute = execute;
        }

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => _execute(parameter);
    }
}
