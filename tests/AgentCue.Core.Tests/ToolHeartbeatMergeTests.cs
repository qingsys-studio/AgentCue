using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// preToolUse / postToolUse 心跳必须并回同一张 running 卡片，而不是按工具名各留一张。
/// </summary>
public class ToolHeartbeatMergeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 6, 0, TimeSpan.Zero);
    private const string Workspace = @"E:\work\026-AgentCue";
    private const string Prompt = "把登录页的错误提示改成中文";

    [Fact]
    public async Task SameSession_ToolSteps_RefreshSubtitleInPlace()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Card("prompt", "conv-9", Prompt, "conv-9", T0, tool: null));

        var steps = new[] { "List", "Write", "Grep" };
        for (var i = 0; i < steps.Length; i++)
        {
            await engine.EnqueueEventAsync(Card(
                "tool-" + steps[i],
                "conv-9",
                "026-AgentCue",
                "工具调用: " + steps[i],
                T0.AddSeconds(i + 1),
                "工具调用: " + steps[i]));

            var only = Assert.Single(engine.GetSnapshot());
            Assert.Equal("prompt", only.EventId);
            Assert.Equal(Prompt, only.Title);
            Assert.Equal("工具调用: " + steps[i], only.Subtitle);
            Assert.Equal("登录页", only.RoutePayload[AgentTaskEvent.ConversationTitleKey]);
        }
    }

    [Fact]
    public async Task GenerationIdDrift_SameWindow_StillOneCard_ThenCompletedClearsRunning()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Card("prompt", "conv-9", Prompt, "conv-9", T0, tool: null, host: "100"));

        await engine.EnqueueEventAsync(Card("gen-1", "gen-1", "026-AgentCue", "工具调用: List", T0.AddSeconds(1), "工具调用: List", "100"));
        await engine.EnqueueEventAsync(Card("gen-2", "gen-2", "026-AgentCue", "工具调用: Write", T0.AddSeconds(2), "工具调用: Write", "100"));

        var running = Assert.Single(engine.GetSnapshot());
        Assert.Equal("prompt", running.EventId);
        Assert.Equal("conv-9", running.ContextKey);
        Assert.Equal(Prompt, running.Title);
        Assert.Equal("工具调用: Write", running.Subtitle);

        await engine.EnqueueEventAsync(Card(
            "done",
            "conv-9",
            "改完了",
            "conv-9",
            T0.AddSeconds(3),
            tool: null,
            host: "100",
            kind: AgentTaskKind.Completed));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsRunning);
    }

    [Fact]
    public async Task ToolHeartbeat_WithoutWorkspaceOrExistingWindow_IsDropped()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(new AgentTaskEvent(
            "orphan",
            "cursor",
            "gen-orphan",
            "任务执行中",
            "工具调用: Shell",
            AgentTaskState.Running,
            T0,
            "workspace",
            new Dictionary<string, string>
            {
                [AgentTaskEvent.ToolActionKey] = "工具调用: Shell",
                [AgentTaskEvent.TitleFallbackKey] = AgentTaskKind.Running
            },
            AgentTaskKind.Running));

        Assert.Empty(engine.GetSnapshot());
    }

    [Fact]
    public async Task DifferentConversationTitles_StaySeparate()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));
        await engine.EnqueueEventAsync(Card("a", "conv-a", "会话 A", "conv-a", T0, tool: null, conversation: "会话 A"));
        await engine.EnqueueEventAsync(Card("b", "conv-a", "会话 B", "工具调用: List", T0.AddSeconds(1), "工具调用: List", conversation: "会话 B"));

        Assert.Equal(2, engine.GetSnapshot().Count);
    }

    private static AgentTaskEvent Card(
        string id,
        string contextKey,
        string title,
        string? subtitle,
        DateTimeOffset timestamp,
        string? tool,
        string? host = null,
        string? conversation = "登录页",
        string kind = AgentTaskKind.Running)
    {
        var payload = new Dictionary<string, string>
        {
            ["workspacePath"] = Workspace
        };
        if (conversation is not null)
        {
            payload[AgentTaskEvent.ConversationTitleKey] = conversation;
        }

        if (host is not null)
        {
            payload[AgentTaskEvent.HostHwndKey] = host;
        }

        if (tool is not null)
        {
            payload[AgentTaskEvent.ToolActionKey] = tool;
        }

        var state = kind == AgentTaskKind.Running ? AgentTaskState.Running : AgentTaskState.Completed;
        return new AgentTaskEvent(
            id,
            "cursor",
            contextKey,
            title,
            subtitle,
            state,
            timestamp,
            "workspace",
            payload,
            kind);
    }
}
