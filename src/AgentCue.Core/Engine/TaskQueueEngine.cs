using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Models;

namespace AgentCue.Core.Engine;

/// <summary>
/// 线程安全的待办队列。相同 <c>SourceId + ContextKey</c> 的 <see cref="AgentTaskState.Completed"/>
/// 事件以最新一条的时间戳为锚：时间差小于防抖窗口则原位替换，否则追加为新项。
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

    private void ApplyEnqueue(AgentTaskEvent evt)
    {
        if (evt.State == AgentTaskState.Completed)
        {
            var matchIndex = FindLatestCompletedIndex(evt.SourceId, evt.ContextKey);
            if (matchIndex >= 0)
            {
                var delta = evt.Timestamp - _items[matchIndex].Timestamp;
                if (delta >= TimeSpan.Zero && delta < _debounceWindow)
                {
                    _items[matchIndex] = evt;
                    return;
                }
            }
        }

        _items.Add(evt);
    }

    private int FindLatestCompletedIndex(string sourceId, string contextKey)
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
        return evt with { RoutePayload = payload };
    }

    private static RulesConfig RequireRules(RulesConfig rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules;
    }
}
