using AgentCue.App.ViewModels;

namespace AgentCue.App.Tests;

public class IslandVisualStateTests
{
    [Theory]
    [InlineData(IslandVisualState.Idle, IslandVisualState.Idle)]
    [InlineData(IslandVisualState.Pill, IslandVisualState.Idle)]
    [InlineData(IslandVisualState.Expanded, IslandVisualState.Expanded)]
    public void EmptyQueue_ReturnsIdle_UnlessHoverExpanded(IslandVisualState current, IslandVisualState expected)
    {
        Assert.Equal(expected, IslandViewModel.AfterQueueChanged(current, 0));
    }

    [Fact]
    public void IdleWithTasks_BecomesPill()
    {
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.AfterQueueChanged(IslandVisualState.Idle, 1));
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.AfterQueueChanged(IslandVisualState.Idle, 4));
    }

    [Fact]
    public void PillWithTasks_StaysPill()
    {
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.AfterQueueChanged(IslandVisualState.Pill, 2));
    }

    [Fact]
    public void ExpandedWithTasks_StaysExpanded()
    {
        Assert.Equal(IslandVisualState.Expanded, IslandViewModel.AfterQueueChanged(IslandVisualState.Expanded, 3));
    }

    [Fact]
    public void Toggle_SwitchesPillAndExpanded_AndLeavesIdle()
    {
        Assert.Equal(IslandVisualState.Expanded, IslandViewModel.Toggle(IslandVisualState.Pill));
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.Toggle(IslandVisualState.Expanded));
        Assert.Equal(IslandVisualState.Idle, IslandViewModel.Toggle(IslandVisualState.Idle));
    }

    [Fact]
    public void Collapse_ReturnsExpandedToPill()
    {
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.Collapse(IslandVisualState.Expanded));
        Assert.Equal(IslandVisualState.Pill, IslandViewModel.Collapse(IslandVisualState.Pill));
        Assert.Equal(IslandVisualState.Idle, IslandViewModel.Collapse(IslandVisualState.Idle));
    }

    [Theory]
    [InlineData("cursor", "Cursor")]
    [InlineData("antigravity", "Antigravity")]
    [InlineData("CLI", "CLI")]
    [InlineData("web", "Web")]
    [InlineData("custom", "custom")]
    public void ChannelLabel_MapsKnownSources(string sourceId, string expected)
    {
        Assert.Equal(expected, IslandViewModel.ChannelLabel(sourceId));
    }
}
