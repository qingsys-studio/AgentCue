namespace AgentCue.Routers;

/// <summary>
/// 会话树里的一个可点节点。测试用抽象节点，生产路径由 UIA 扫描填上回调。
/// </summary>
public sealed class SessionNode
{
    public SessionNode(
        string name,
        string controlType,
        bool isSelected = false,
        Action? select = null,
        Action? invoke = null,
        Action? click = null)
    {
        Name = name ?? string.Empty;
        ControlType = controlType ?? string.Empty;
        IsSelected = isSelected;
        Select = select;
        Invoke = invoke;
        Click = click;
    }

    public string Name { get; }

    /// <summary>TabItem、ListItem 或 Button。</summary>
    public string ControlType { get; }

    public bool IsSelected { get; }

    public Action? Select { get; }

    public Action? Invoke { get; }

    public Action? Click { get; }

    /// <summary>优先选中，其次调用，最后点击中心点。前一步抛错时继续尝试下一步。</summary>
    public bool Activate()
    {
        return Try(Select) || Try(Invoke) || Try(Click);
    }

    private static bool Try(Action? action)
    {
        if (action is null)
        {
            return false;
        }

        try
        {
            action();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
