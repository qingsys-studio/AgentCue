namespace AgentCue.Core.Models;

/// <summary>
/// 任务事件的<em>语义类别</em>，与 <see cref="AgentTaskState"/>（运行/完成/失败）正交。
/// <para>
/// <c>running</c>：任务仍在执行，属于"进行中"；
/// <c>completed</c>：一次任务已经结束，属于"告知"；
/// <c>action-required</c>：智能体在等用户做选择或审批，属于"催办"。
/// 灵动岛据此做视觉分层（蓝色执行中 / 青色完成 / 琥珀色待确认）。
/// </para>
/// </summary>
public static class AgentTaskKind
{
    /// <summary>默认值：普通任务完成。</summary>
    public const string Completed = "completed";

    /// <summary>等待用户交互：选择、审批、权限确认等。</summary>
    public const string ActionRequired = "action-required";

    /// <summary>任务仍在后台执行，尚未结束，也还没有轮到用户操作。</summary>
    public const string Running = "running";

    /// <summary>
    /// 把外部输入（CLI 参数、HTTP 载荷、旧快照）归一化为三个合法值之一。
    /// 空值、空白与无法识别的值一律回落到 <see cref="Completed"/>，保证向后兼容。
    /// </summary>
    public static string Normalize(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return Completed;
        }

        var value = kind.Trim();
        if (value.Equals(Running, StringComparison.OrdinalIgnoreCase))
        {
            return Running;
        }

        if (value.Equals(ActionRequired, StringComparison.OrdinalIgnoreCase)
            || value.Equals("action required", StringComparison.OrdinalIgnoreCase)
            || value.Equals("action_required", StringComparison.OrdinalIgnoreCase)
            || value.Equals("actionrequired", StringComparison.OrdinalIgnoreCase))
        {
            return ActionRequired;
        }

        return Completed;
    }

    /// <summary>是否为"等待用户操作"类别。</summary>
    public static bool IsActionRequired(string? kind)
    {
        return string.Equals(Normalize(kind), ActionRequired, StringComparison.Ordinal);
    }

    /// <summary>是否为"仍在执行"类别。</summary>
    public static bool IsRunning(string? kind)
    {
        return string.Equals(Normalize(kind), Running, StringComparison.Ordinal);
    }
}
