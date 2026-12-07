using AgentCue.Core.Abstractions;
using AgentCue.Core.Models;

namespace AgentCue.Routers;

public sealed class TaskRouter
{
    private readonly IReadOnlyList<ITargetActivator> _activators;

    public TaskRouter(IEnumerable<ITargetActivator> activators)
    {
        ArgumentNullException.ThrowIfNull(activators);
        _activators = activators.ToArray();
    }

    public bool CanRoute(string routeType)
    {
        return _activators.Any(activator => activator.CanHandle(routeType));
    }

    public async Task<bool> ActivateAsync(AgentTaskEvent task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        foreach (var activator in _activators)
        {
            if (!activator.CanHandle(task.RouteType))
            {
                continue;
            }

            return await activator.ActivateAsync(task.RoutePayload, ct).ConfigureAwait(false);
        }

        return false;
    }
}
