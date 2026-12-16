namespace AgentCue.Routers;

/// <summary>
/// 会话节点匹配。只看名称和控件类型，不接触 UIA，方便单测锁定“唯一才点、重名放弃”。
/// </summary>
public static class SessionLocator
{
    public static bool TryActivate(IReadOnlyList<SessionNode> nodes, SessionFocusRequest request)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(request);

        if (IsWindowsTerminal(request.ProcessName))
        {
            return TryActivateTerminal(nodes, request.ConversationTitle, request.WorkspaceLeaf);
        }

        if (IsCursorOrAntigravity(request.ProcessName))
        {
            return TryActivateEditor(nodes, request.ConversationTitle);
        }

        return false;
    }

    /// <summary>当前选中或持有键盘焦点的标签 / 列表项标题。</summary>
    public static string? ReadActiveTitle(IReadOnlyList<SessionNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        foreach (var node in nodes)
        {
            if (!node.IsSelected || string.IsNullOrWhiteSpace(node.Name))
            {
                continue;
            }

            if (node.ControlType is "TabItem" or "ListItem")
            {
                return node.Name;
            }
        }

        return null;
    }

    public static string? WorkspaceLeaf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().TrimEnd('\\', '/');
        var slash = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        var leaf = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(leaf) ? null : leaf;
    }

    public static bool IsWindowsTerminal(string? processName)
    {
        var name = Normalize(processName);
        return name is "windowsterminal" or "wt" or "openconsole"
            || name.Contains("windowsterminal", StringComparison.Ordinal);
    }

    public static bool IsCursorOrAntigravity(string? processName)
    {
        var name = Normalize(processName);
        return name.Contains("cursor", StringComparison.Ordinal)
            || name.Contains("antigravity", StringComparison.Ordinal);
    }

    private static bool TryActivateTerminal(
        IReadOnlyList<SessionNode> nodes,
        string? conversationTitle,
        string? workspaceLeaf)
    {
        var bestScore = 0;
        SessionNode? winner = null;
        var tie = false;
        foreach (var node in nodes)
        {
            if (!node.ControlType.Equals("TabItem", StringComparison.Ordinal))
            {
                continue;
            }

            var score = Score(node.Name, conversationTitle, workspaceLeaf);
            if (score <= 0)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                winner = node;
                tie = false;
            }
            else if (score == bestScore)
            {
                tie = true;
            }
        }

        if (winner is null || tie)
        {
            return false;
        }

        return winner.Activate();
    }

    private static bool TryActivateEditor(IReadOnlyList<SessionNode> nodes, string? conversationTitle)
    {
        if (string.IsNullOrWhiteSpace(conversationTitle))
        {
            return false;
        }

        SessionNode? winner = null;
        foreach (var node in nodes)
        {
            if (node.ControlType is not ("TabItem" or "ListItem" or "Button"))
            {
                continue;
            }

            if (!IsPrefixMatch(node.Name, conversationTitle))
            {
                continue;
            }

            if (winner is not null)
            {
                return false;
            }

            winner = node;
        }

        return winner is not null && winner.Activate();
    }

    private static int Score(string name, string? conversationTitle, string? workspaceLeaf)
    {
        var byTitle = ScoreNeedle(name, conversationTitle);
        var byWorkspace = ScoreNeedle(name, workspaceLeaf);
        return Math.Max(byTitle, byWorkspace);
    }

    private static int ScoreNeedle(string name, string? needle)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(needle))
        {
            return 0;
        }

        if (name.Equals(needle, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (Math.Min(name.Trim().Length, needle.Trim().Length) < 4)
        {
            return 0;
        }

        if (name.StartsWith(needle, StringComparison.OrdinalIgnoreCase)
            || needle.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (name.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || needle.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static bool IsPrefixMatch(string name, string conversationTitle)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.StartsWith(conversationTitle, StringComparison.OrdinalIgnoreCase)
            || conversationTitle.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            var shorter = Math.Min(name.Trim().Length, conversationTitle.Trim().Length);
            return shorter >= 4;
        }

        return false;
    }

    private static string Normalize(string? processName)
    {
        return (processName ?? string.Empty).Trim().ToLowerInvariant();
    }
}
