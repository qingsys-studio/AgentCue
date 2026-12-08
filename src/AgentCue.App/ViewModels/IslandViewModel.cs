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
    private int _mockSequence;
    private IslandVisualState _visualState = IslandVisualState.Idle;
    private int _pendingCount;
    private string _latestTitle = string.Empty;
    private string _latestSourceId = string.Empty;
    private string _latestChannelLabel = string.Empty;
    private bool _latestIsActionRequired;
    private string _headerText;
    private string _badgeText = "0";
    private IReadOnlyList<AgentTaskEvent> _lastSnapshot = [];

    public IslandViewModel(
        TaskQueueEngine engine,
        Dispatcher dispatcher,
        TaskRouter? router = null,
        Func<AgentTaskEvent, Task>? route = null,
        LocalizationService? localization = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _engine = engine;
        _dispatcher = dispatcher;
        _router = router;
        _route = route ?? DefaultRouteAsync;
        _l10n = localization ?? LocalizationService.Current;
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
            }
        }
    }

    /// <summary>展开面板中所有静态文案（随语言切换即时刷新）。</summary>
    public string ClearAllLabel => _l10n.Get("Island.ClearAll");

    public string DismissLabel => _l10n.Get("Island.Dismiss");

    public string IdleHint => _l10n.Get("Island.IdleHint");

    public string PillHint => _l10n.Get("Island.PillHint");

    public string CardDefaultSubtitle => _l10n.Get("Island.CardDefaultSubtitle");

    /// <summary>待确认卡片角标文案（"等待确认" / "Action Required"）。</summary>
    public string ActionRequiredBadge => _l10n.Get("State.ActionRequired");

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

    /// <summary>
    /// 收起态胶囊的驱动状态：有待确认 → <c>action-required</c>，否则 <c>completed</c>。
    /// XAML 用它切换配色与动效；空闲态（PendingCount == 0）由 <see cref="IsPillActive"/> 单独控制，
    /// 保证"空闲保持克制静默"。
    /// </summary>
    public string PillStatusKind => _latestIsActionRequired
        ? AgentTaskKind.ActionRequired
        : AgentTaskKind.Completed;

    /// <summary>胶囊动效是否应当运行：只有确实有任务时才呼吸，空闲态不打扰。</summary>
    public bool IsPillActive => _pendingCount > 0;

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
            return IslandVisualState.Idle;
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

        await _route(task).ConfigureAwait(true);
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
        // 用最近一次快照重建集合：卡片数据模板里的转换器（状态标签、默认副标题）
        // 会随容器重建重新取值，从而实现"切换语言后卡片文案立即变化"。
        var snapshot = _lastSnapshot;
        HeaderText = _l10n.Format("Island.Header", PendingCount);
        OnPropertyChanged(nameof(ClearAllLabel));
        OnPropertyChanged(nameof(DismissLabel));
        OnPropertyChanged(nameof(IdleHint));
        OnPropertyChanged(nameof(PillHint));
        OnPropertyChanged(nameof(CardDefaultSubtitle));
        OnPropertyChanged(nameof(ActionRequiredBadge));
        OnPropertyChanged(nameof(HasActionRequired));

        Tasks.Clear();
        foreach (var item in snapshot)
        {
            Tasks.Add(item);
        }
    }

    private async Task DefaultRouteAsync(AgentTaskEvent task)
    {
        if (_router is not null && _router.CanRoute(task.RouteType))
        {
            var activated = await _router.ActivateAsync(task).ConfigureAwait(true);
            if (!activated)
            {
                NotificationRaised?.Invoke(this, new IslandNotificationEventArgs(
                    _l10n.Get("Balloon.AgentCue"),
                    _l10n.Get("Island.TargetClosed")));
            }
        }

        await _engine.DismissAsync(task.EventId).ConfigureAwait(true);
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
        foreach (var item in items)
        {
            Tasks.Add(item);
        }

        PendingCount = items.Count;
        var latest = items.Count == 0 ? null : items.MaxBy(item => item.Timestamp);
        LatestTitle = latest?.Title ?? string.Empty;
        LatestSourceId = latest?.SourceId ?? string.Empty;
        LatestChannelLabel = ChannelLabel(LatestSourceId);

        // 只要队列里有任意一条待确认，收起态就应当提示——否则"完成"压在"等确认"之上时用户毫无感知。
        var hasActionRequired = items.Any(item => item.IsActionRequired);
        if (SetField(ref _latestIsActionRequired, hasActionRequired, nameof(LatestIsActionRequired)))
        {
            OnPropertyChanged(nameof(HasActionRequired));
            OnPropertyChanged(nameof(PillStatusKind));
        }

        VisualState = AfterQueueChanged(VisualState, items.Count);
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
