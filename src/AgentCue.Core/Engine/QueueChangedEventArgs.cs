using AgentCue.Core.Models;

namespace AgentCue.Core.Engine;

public sealed class QueueChangedEventArgs : EventArgs
{
    public QueueChangedEventArgs(IReadOnlyList<AgentTaskEvent> items)
    {
        Items = items;
    }

    public IReadOnlyList<AgentTaskEvent> Items { get; }
}
