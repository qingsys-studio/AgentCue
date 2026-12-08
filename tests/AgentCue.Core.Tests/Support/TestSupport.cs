using AgentCue.Core.Abstractions;
using AgentCue.Core.Models;

namespace AgentCue.Core.Tests.Support;

internal static class EventFactory
{
    public static AgentTaskEvent Create(
        string eventId,
        string sourceId,
        string contextKey,
        AgentTaskState state,
        DateTimeOffset timestamp,
        string title,
        string? subtitle = null,
        string routeType = "workspace",
        Dictionary<string, string>? routePayload = null,
        string kind = AgentTaskKind.Completed)
    {
        return new AgentTaskEvent(
            eventId,
            sourceId,
            contextKey,
            title,
            subtitle,
            state,
            timestamp,
            routeType,
            routePayload ?? new Dictionary<string, string>(),
            kind);
    }

    public static AgentTaskEvent Completed(
        string eventId,
        string sourceId,
        string contextKey,
        DateTimeOffset timestamp,
        string title,
        string? subtitle = null,
        string routeType = "workspace",
        Dictionary<string, string>? routePayload = null)
    {
        return Create(
            eventId,
            sourceId,
            contextKey,
            AgentTaskState.Completed,
            timestamp,
            title,
            subtitle,
            routeType,
            routePayload);
    }
}

internal sealed class InMemoryQueueStore : IQueueStore
{
    public InMemoryQueueStore(IEnumerable<AgentTaskEvent>? seed = null)
    {
        Items = seed?.ToArray() ?? Array.Empty<AgentTaskEvent>();
    }

    public IReadOnlyList<AgentTaskEvent> Items { get; private set; }

    public int SaveCount { get; private set; }

    public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Items);
    }

    public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(items);
        Items = items.ToArray();
        SaveCount++;
        return Task.CompletedTask;
    }
}

internal sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        Root = Path.Combine(AppContext.BaseDirectory, "agentcue-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string GetPath(string relative)
    {
        return Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
