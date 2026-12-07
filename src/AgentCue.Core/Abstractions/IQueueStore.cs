using AgentCue.Core.Models;

namespace AgentCue.Core.Abstractions;

public interface IQueueStore
{
    Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct);

    Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct);
}
