using System.Text.Json.Serialization;

namespace AgentCue.Core.Models;

public enum AgentTaskState
{
    Running,
    Completed,
    Failed
}

/// <summary>
/// 采集器产出的标准化任务事件。记录本身不可变；<see cref="RoutePayload"/> 在入队时会被复制。
/// <para>
/// <see cref="Kind"/> 描述事件语义（<c>running</c> / <c>completed</c> / <c>action-required</c>），
/// 与 <see cref="State"/> 正交：待确认事件仍然是一次可点击的提醒，
/// 只是视觉上要和其他已完成提醒区分开。
/// </para>
/// <para>
/// 构造参数带默认值，因此旧版 <c>queue.snapshot.json</c>（不含 <c>Kind</c> 字段）
/// 反序列化时自动回落为 <see cref="AgentTaskKind.Completed"/>，天然向后兼容。
/// </para>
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
    Dictionary<string, string> RoutePayload,
    string Kind = AgentTaskKind.Completed)
{
    /// <summary>归一化后的语义类别（只含三个合法值之一）。不参与序列化，避免污染快照文件。</summary>
    [JsonIgnore]
    public string NormalizedKind => AgentTaskKind.Normalize(Kind);

    /// <summary>该事件是否在等待用户做选择 / 审批。不参与序列化。</summary>
    [JsonIgnore]
    public bool IsActionRequired => AgentTaskKind.IsActionRequired(Kind);

    /// <summary>该事件是否仍在执行。不参与序列化。</summary>
    [JsonIgnore]
    public bool IsRunning => AgentTaskKind.IsRunning(Kind);
}
