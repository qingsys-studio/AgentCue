namespace AgentCue.Core.Models;

public enum AgentTaskState
{
    Running,
    Completed,
    Failed
}

/// <summary>
/// 采集器产出的标准化任务事件。记录本身不可变；<see cref="RoutePayload"/> 在入队时会被复制。
/// </summary>
public sealed record AgentTaskEvent(
    string EventId,
    string SourceId,
    string ContextKey,
    string Title,
    string? Subtitle,
    AgentTaskState State,
    DateTimeOffset Timestamp,
    string RouteType,
    Dictionary<string, string> RoutePayload);
