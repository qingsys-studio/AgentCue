namespace AgentCue.Routers;

/// <summary>
/// 一次节点展开的结果。Document 这类容器 <see cref="Include"/> 为 false，
/// 但 <see cref="Children"/> 仍会继续向下走。
/// </summary>
public readonly record struct SessionVisit<T>(
    string Name,
    string ControlType,
    bool Include,
    bool IsSelected,
    IReadOnlyList<T> Children,
    Action? Select,
    Action? Invoke,
    Action? Click);

/// <summary>
/// 会话树的有界广度优先遍历。Electron / Chromium 把全部控件放在 Document 下面，
/// 因此 Document 只是容器，不能剪掉。每个节点都检查取消标记。
/// </summary>
public static class SessionTreeWalker
{
    public const int MaxDepth = 18;

    public const int MaxNodes = 1500;

    public static IReadOnlyList<SessionNode> Collect<T>(
        T root,
        Func<T, CancellationToken, SessionVisit<T>> expand,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expand);
        cancellationToken.ThrowIfCancellationRequested();

        var list = new List<SessionNode>();
        var queue = new Queue<(T Node, int Depth)>();
        queue.Enqueue((root, 0));
        var seen = 0;
        while (queue.Count > 0 && seen < MaxNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (node, depth) = queue.Dequeue();
            seen++;

            SessionVisit<T> visit;
            try
            {
                visit = expand(node, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                continue;
            }

            if (visit.Include
                && !string.IsNullOrWhiteSpace(visit.Name)
                && visit.ControlType is "TabItem" or "ListItem" or "Button")
            {
                var select = visit.Select;
                var invoke = visit.Invoke;
                var click = visit.Click;
                list.Add(new SessionNode(
                    visit.Name,
                    visit.ControlType,
                    visit.IsSelected,
                    select: select is null ? null : () => select(),
                    invoke: invoke is null ? null : () => invoke(),
                    click: click is null ? null : () => click()));
            }

            if (depth >= MaxDepth || visit.Children is null || visit.Children.Count == 0)
            {
                continue;
            }

            foreach (var child in visit.Children)
            {
                queue.Enqueue((child, depth + 1));
            }
        }

        return list;
    }
}
