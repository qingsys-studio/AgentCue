using System.Runtime.InteropServices;
using System.Windows.Automation;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// 从已置顶的顶层窗口读取一层有界的 UIA 节点，供 <see cref="SessionNavigator"/> 做会话匹配。
/// 扫描方负责 250ms 超时；这里每走一个节点都看取消标记，避免超时之后还去点控件。
/// </summary>
internal static class UiaSessionTree
{
    private const int MaxDepth = 8;
    private const int MaxNodes = 400;

    public static IReadOnlyList<SessionNode> Read(IntPtr hwnd, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hwnd == IntPtr.Zero)
        {
            return [];
        }

        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch (Exception)
        {
            return [];
        }

        if (root is null)
        {
            return [];
        }

        var list = new List<SessionNode>();
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        var seen = 0;
        while (queue.Count > 0 && seen < MaxNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (element, depth) = queue.Dequeue();
            seen++;

            ControlType? controlType = null;
            string name = string.Empty;
            try
            {
                controlType = element.Current.ControlType;
                name = element.Current.Name ?? string.Empty;
            }
            catch (Exception)
            {
                continue;
            }

            if (controlType == ControlType.Document)
            {
                continue;
            }

            if (IsSessionControl(controlType) && !string.IsNullOrWhiteSpace(name))
            {
                list.Add(ToNode(element, controlType!, name));
            }

            if (depth >= MaxDepth)
            {
                continue;
            }

            AutomationElementCollection? children;
            try
            {
                children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (AutomationElement child in children)
            {
                queue.Enqueue((child, depth + 1));
            }
        }

        return list;
    }

    private static bool IsSessionControl(ControlType? controlType)
    {
        return controlType == ControlType.TabItem
            || controlType == ControlType.ListItem
            || controlType == ControlType.Button;
    }

    private static SessionNode ToNode(AutomationElement element, ControlType controlType, string name)
    {
        var kind = controlType == ControlType.TabItem
            ? "TabItem"
            : controlType == ControlType.ListItem
                ? "ListItem"
                : "Button";
        var selected = IsSelected(element);
        return new SessionNode(
            name,
            kind,
            selected,
            select: () => TrySelect(element),
            invoke: () => TryInvoke(element),
            click: () => ClickCenter(element));
    }

    private static bool IsSelected(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var raw)
                && raw is SelectionItemPattern selection
                && selection.Current.IsSelected)
            {
                return true;
            }
        }
        catch (Exception)
        {
            return false;
        }

        try
        {
            return element.Current.HasKeyboardFocus;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TrySelect(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var raw)
            && raw is SelectionItemPattern selection)
        {
            selection.Select();
            return;
        }

        throw new InvalidOperationException("SelectionItemPattern missing");
    }

    private static void TryInvoke(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var raw) && raw is InvokePattern invoke)
        {
            invoke.Invoke();
            return;
        }

        throw new InvalidOperationException("InvokePattern missing");
    }

    private static void ClickCenter(AutomationElement element)
    {
        var rect = element.Current.BoundingRectangle;
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var x = (int)Math.Round(rect.Left + (rect.Width / 2));
        var y = (int)Math.Round(rect.Top + (rect.Height / 2));
        SetCursorPos(x, y);
        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
    }

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
