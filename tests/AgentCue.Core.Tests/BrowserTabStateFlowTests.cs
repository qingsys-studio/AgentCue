using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Tests.Support;

namespace AgentCue.Core.Tests;

/// <summary>
/// 浏览器扩展通道的状态流转：同一标签页（<c>ContextKey = browser-tab:{id}</c>）
/// 的 running → completed 必须原地翻转成一张卡，不能并存两张。
/// <para>
/// 与 Cursor 钩子的区别：浏览器事件的副标题固定为「网页生成中 / 网页生成完成」，
/// 因此 <c>FindSameTaskIndex</c>（要求 ContextKey + Subtitle 都相同）在 running
/// 阶段命中不了 completed 的副标题，必须靠 running 分支的原地翻转兜住。
/// </para>
/// </summary>
public class BrowserTabStateFlowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 13, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SameTab_RunningThenCompleted_EndsAsSingleCompletedCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Card("run", "browser-tab:42", AgentTaskKind.Running, "网页生成中", T0));
        Assert.Single(engine.GetSnapshot());

        await engine.EnqueueEventAsync(Card("done", "browser-tab:42", AgentTaskKind.Completed, "网页生成完成", T0.AddSeconds(30)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsRunning);
        Assert.Equal("browser-tab:42", only.ContextKey);
    }

    /// <summary>生成期间的多次 running 心跳只留一张卡。</summary>
    [Fact]
    public async Task SameTab_RepeatedRunningHeartbeats_StayOneCard()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        for (var i = 0; i < 5; i++)
        {
            await engine.EnqueueEventAsync(Card(
                "run-" + i,
                "browser-tab:7",
                AgentTaskKind.Running,
                "网页生成中",
                T0.AddSeconds(i * 5)));
        }

        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsRunning);
        Assert.Equal(T0.AddSeconds(20), only.Timestamp);
    }

    /// <summary>不同标签页必须各留一张卡，不能因为都来自浏览器就合并。</summary>
    [Fact]
    public async Task DifferentTabs_StaySeparate()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Card("a", "browser-tab:1", AgentTaskKind.Running, "网页生成中", T0));
        await engine.EnqueueEventAsync(Card("b", "browser-tab:2", AgentTaskKind.Running, "网页生成中", T0.AddSeconds(1)));

        Assert.Equal(2, engine.GetSnapshot().Count);
    }

    /// <summary>
    /// 完整流程：running → completed → 同一标签页再次 running（用户追问）。
    /// 旧 completed 应被翻转回 running，而不是与新的 running 并存。
    /// </summary>
    [Fact]
    public async Task SameTab_CompletedThenRunningAgain_DoesNotKeepBoth()
    {
        var engine = new TaskQueueEngine(new InMemoryQueueStore(), TimeSpan.FromSeconds(3));

        await engine.EnqueueEventAsync(Card("run-1", "browser-tab:5", AgentTaskKind.Running, "网页生成中", T0));
        await engine.EnqueueEventAsync(Card("done-1", "browser-tab:5", AgentTaskKind.Completed, "网页生成完成", T0.AddSeconds(20)));
        await engine.EnqueueEventAsync(Card("run-2", "browser-tab:5", AgentTaskKind.Running, "网页生成中", T0.AddSeconds(40)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.True(only.IsRunning);
        Assert.Equal(T0.AddSeconds(40), only.Timestamp);
    }

    private static AgentTaskEvent Card(
        string id,
        string contextKey,
        string kind,
        string subtitle,
        DateTimeOffset timestamp)
    {
        var state = AgentTaskKind.IsRunning(kind) ? AgentTaskState.Running : AgentTaskState.Completed;
        return new AgentTaskEvent(
            id,
            "chatgpt",
            contextKey,
            "ChatGPT - 重构登录页",
            subtitle,
            state,
            timestamp,
            "workspace",
            new Dictionary<string, string>
            {
                ["windowHint"] = "ChatGPT - 重构登录页",
                ["tabTitle"] = "ChatGPT - 重构登录页",
                ["tabDomain"] = "chatgpt.com",
                ["appHint"] = "chrome"
            },
            kind);
    }
}
