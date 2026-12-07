namespace AgentCue.Core.Abstractions;

public interface ITargetActivator
{
    bool CanHandle(string routeType);

    Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct);
}
