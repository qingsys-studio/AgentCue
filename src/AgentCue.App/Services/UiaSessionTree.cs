using System.Runtime.InteropServices;
using System.Windows.Automation;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// 从已置顶的顶层窗口读取有界的 UIA 节点，供 <see cref="SessionNavigator"/> 做会话匹配。
/// Electron 的控件都挂在 Document 下，遍历时把 Document 当容器继续向下走。
/// 深度与节点上限与 <see cref="SessionTreeWalker"/> 一致；每个节点都看取消标记。
/// </summary>
internal static class UiaSessionTree
{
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

        return SessionTreeWalker.Collect(root, Expand, cancellationToken);
    }

    private static SessionVisit<AutomationElement> Expand(AutomationElement element, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var controlType = element.Current.ControlType;
        var name = element.Current.Name ?? string.Empty;
        var kind = Kind(controlType);
        var children = ReadChildren(element);
        if (!IsSessionControl(controlType))
        {
            return new SessionVisit<AutomationElement>(name, kind, false, false, children, null, null, null);
        }

        return new SessionVisit<AutomationElement>(
            name,
            kind,
            true,
            IsSelected(element),
            children,
            () => TrySelect(element),
            () => TryInvoke(element),
            () => ClickCenter(element));
    }

    private static IReadOnlyList<AutomationElement> ReadChildren(AutomationElement element)
    {
        try
        {
            var found = element.FindAll(TreeScope.Children, Condition.TrueCondition);
            var children = new List<AutomationElement>(found.Count);
            foreach (AutomationElement child in found)
            {
                children.Add(child);
            }

            return children;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static string Kind(ControlType? controlType)
    {
        if (controlType == ControlType.TabItem)
        {
            return "TabItem";
        }

        if (controlType == ControlType.ListItem)
        {
            return "ListItem";
        }

        if (controlType == ControlType.Button)
        {
            return "Button";
        }

        if (controlType == ControlType.Document)
        {
            return "Document";
        }

        return "Other";
    }

    private static bool IsSessionControl(ControlType? controlType)
    {
        return controlType == ControlType.TabItem
            || controlType == ControlType.ListItem
            || controlType == ControlType.Button;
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
