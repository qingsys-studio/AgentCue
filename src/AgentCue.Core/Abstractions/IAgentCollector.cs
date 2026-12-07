using AgentCue.Core.Models;

namespace AgentCue.Core.Abstractions;

/// <summary>
/// 采集器事件委托。签名与 <see cref="System.EventHandler{TEventArgs}"/> 一致。
/// <see cref="AgentTaskEvent"/> 是 record，不能继承 <see cref="EventArgs"/>，因此不能直接使用 BCL 泛型委托。
/// </summary>
public delegate void AgentTaskEventHandler(object? sender, AgentTaskEvent e);

public interface IAgentCollector
{
    string Id { get; }

    Task StartAsync(CancellationToken ct);

    Task StopAsync(CancellationToken ct);

    event AgentTaskEventHandler? EventProduced;
}
