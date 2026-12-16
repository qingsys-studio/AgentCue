namespace AgentCue.Routers;

/// <summary>
/// 会话节点匹配。只看名称和控件类型，不接触 UIA，方便单测锁定“唯一才点、重名放弃”。
/// </summary>
public static class SessionLocator
{
    public static bool TryActivate(IReadOnlyList<SessionNode> nodes, SessionFocusRequest request)
    {
        return Inspect(nodes, request).Activated;
    }

    /// <summary>
    /// 匹配并在唯一命中时激活。结果里的 <see cref="SessionActivation.Outcome"/>
    /// 供诊断日志区分 matched / no-match / ambiguous / skipped。
    /// </summary>
    public static SessionActivation Inspect(IReadOnlyList<SessionNode> nodes, SessionFocusRequest request)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(request);

        if (IsWindowsTerminal(request.ProcessName))
        {
            return MatchTerminal(nodes, request.ConversationTitle, request.WorkspaceLeaf);
        }

        if (IsCursorOrAntigravity(request.ProcessName))
        {
            return MatchEditor(nodes, request.ConversationTitle, request.WorkspaceLeaf);
        }

        return new SessionActivation("skipped", false, []);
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

    private static SessionActivation MatchTerminal(
        IReadOnlyList<SessionNode> nodes,
        string? conversationTitle,
        string? workspaceLeaf)
    {
        var names = InteractiveNames(nodes);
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

        if (winner is null)
        {
            return new SessionActivation("no-match", false, names);
        }

        if (tie)
        {
            return new SessionActivation("ambiguous", false, names);
        }

        return winner.Activate()
            ? new SessionActivation("matched", true, [])
            : new SessionActivation("no-match", false, names);
    }

    private static SessionActivation MatchEditor(
        IReadOnlyList<SessionNode> nodes,
        string? conversationTitle,
        string? workspaceLeaf)
    {
        var names = InteractiveNames(nodes);
        var interactive = new List<SessionNode>();
        foreach (var node in nodes)
        {
            if (node.ControlType is "TabItem" or "ListItem" or "Button")
            {
                interactive.Add(node);
            }
        }

        if (!string.IsNullOrWhiteSpace(conversationTitle))
        {
            var prefix = Unique(interactive, node => IsPrefixMatch(node.Name, conversationTitle));
            if (prefix.Count > 1)
            {
                return new SessionActivation("ambiguous", false, names);
            }

            if (prefix.Count == 1)
            {
                return Activate(prefix[0], names);
            }

            var containsTitle = Unique(interactive, node => ContainsMatch(node.Name, conversationTitle));
            if (containsTitle.Count > 1)
            {
                return new SessionActivation("ambiguous", false, names);
            }

            if (containsTitle.Count == 1)
            {
                return Activate(containsTitle[0], names);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceLeaf))
        {
            var containsWorkspace = Unique(interactive, node => ContainsMatch(node.Name, workspaceLeaf));
            if (containsWorkspace.Count > 1)
            {
                return new SessionActivation("ambiguous", false, names);
            }

            if (containsWorkspace.Count == 1)
            {
                return Activate(containsWorkspace[0], names);
            }
        }

        return new SessionActivation("no-match", false, names);
    }

    private static SessionActivation Activate(SessionNode winner, IReadOnlyList<string> names)
    {
        return winner.Activate()
            ? new SessionActivation("matched", true, [])
            : new SessionActivation("no-match", false, names);
    }

    private static List<SessionNode> Unique(IReadOnlyList<SessionNode> nodes, Func<SessionNode, bool> match)
    {
        var hits = new List<SessionNode>();
        foreach (var node in nodes)
        {
            if (match(node))
            {
                hits.Add(node);
            }
        }

        return hits;
    }

    private static List<string> InteractiveNames(IReadOnlyList<SessionNode> nodes)
    {
        var names = new List<string>();
        foreach (var node in nodes)
        {
            if (node.ControlType is not ("TabItem" or "ListItem" or "Button"))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(node.Name))
            {
                continue;
            }

            names.Add(node.Name.Trim());
        }

        return names;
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

    private static bool ContainsMatch(string name, string? needle)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(needle))
        {
            return false;
        }

        var text = name.Trim();
        var query = needle.Trim();
        if (query.Length < 3 || text.Length < 3)
        {
            return false;
        }

        return text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string? processName)
    {
        return (processName ?? string.Empty).Trim().ToLowerInvariant();
    }
}

/// <summary>会话匹配结果。只有 <see cref="Activated"/> 为 true 时才点过控件。</summary>
public readonly record struct SessionActivation(
    string Outcome,
    bool Activated,
    IReadOnlyList<string> Candidates);
