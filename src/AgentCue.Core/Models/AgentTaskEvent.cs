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

    /// <summary>
    /// 路由载荷里标记“标题是系统兜底文案”的键。
    /// 只在调用方确实没拿到上游标题时写入，真实工程名或用户提示词不会带这个键。
    /// </summary>
    public const string TitleFallbackKey = "titleFallback";

    /// <summary>RoutePayload 中的对话标题指纹。只放在载荷字典里，不作为事件顶层字段序列化。</summary>
    public const string ConversationTitleKey = "conversationTitle";

    /// <summary>RoutePayload 中的宿主顶层窗口句柄（十进制）。只放在载荷字典里。</summary>
    public const string HostHwndKey = "hostHwnd";

    /// <summary>RoutePayload 中的工具动作摘要。心跳合并时用来刷新副标题。</summary>
    public const string ToolActionKey = "toolAction";

    /// <summary>
    /// 当前标题是否应随界面语言切换。
    /// 命中系统兜底标记，或标题恰好是已知的默认文案（中英两套）时返回对应语义；
    /// 否则返回 <c>null</c>，调用方必须原样保留标题。
    /// 不参与序列化，避免给 <c>queue.snapshot.json</c> 增加新的顶层字段。
    /// </summary>
    [JsonIgnore]
    public string? FallbackTitleKind => ResolveFallbackKind(this);

    /// <summary>标题是否属于已知的系统兜底文案（与是否写了标记无关）。</summary>
    public static bool IsKnownFallbackTitle(string? title)
    {
        return MatchKnownTitle(title) is not null;
    }

    /// <summary>解析这张卡片的兜底语义。未知标记不会被放宽成 completed。</summary>
    public static string? ResolveFallbackKind(AgentTaskEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.RoutePayload is not null
            && evt.RoutePayload.TryGetValue(TitleFallbackKey, out var marker)
            && TryNormalizeMarker(marker, out var fromMarker))
        {
            return fromMarker;
        }

        return MatchKnownTitle(evt.Title);
    }

    private static bool TryNormalizeMarker(string? marker, out string kind)
    {
        kind = string.Empty;
        if (string.IsNullOrWhiteSpace(marker))
        {
            return false;
        }

        var value = marker.Trim();
        if (value.Equals(AgentTaskKind.Running, StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentTaskKind.Running;
            return true;
        }

        if (value.Equals(AgentTaskKind.ActionRequired, StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentTaskKind.ActionRequired;
            return true;
        }

        if (value.Equals(AgentTaskKind.Completed, StringComparison.OrdinalIgnoreCase))
        {
            kind = AgentTaskKind.Completed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 已知默认兜底标题。两边语言都收录，这样从中文切到英文再切回来仍能对上。
    /// 比较是整句精确匹配，避免把“任务已完成：发布说明”这类真实标题误伤。
    /// </summary>
    private static string? MatchKnownTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return title.Trim() switch
        {
            "任务已完成" or "Task completed" => AgentTaskKind.Completed,
            "任务执行中" or "Task Running" => AgentTaskKind.Running,
            "等待确认" or "Action Required" or "Action required" => AgentTaskKind.ActionRequired,
            _ => null
        };
    }
}
