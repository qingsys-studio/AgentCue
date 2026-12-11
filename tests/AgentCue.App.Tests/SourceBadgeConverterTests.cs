using System.Globalization;
using System.Windows.Media;
using AgentCue.App.Converters;
using AgentCue.Core.Models;

namespace AgentCue.App.Tests;

public class SourceBadgeConverterTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 6, 54, 28, TimeSpan.Zero);

    [Theory]
    [InlineData("cursor", "Cursor")]
    [InlineData("claude", "Claude")]
    [InlineData("opencode", "OpenCode")]
    [InlineData("codex", "Codex")]
    [InlineData("workbuddy", "WorkBuddy")]
    [InlineData("antigravity", "Antigravity")]
    public void KnownSources_UseShortLabels(string sourceId, string expected)
    {
        var evt = Event(sourceId, null);
        var text = new SourceBadgeTextConverter();
        Assert.Equal(expected, text.Convert(evt, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(expected, SourceBadge.Text(evt));
    }

    [Fact]
    public void ChromeGemini_ShowsWebSite_AndUnknownEdgeStaysWeb()
    {
        var gemini = Event("chrome", new Dictionary<string, string> { ["tabDomain"] = "gemini.google.com" });
        var edge = Event("msedge", new Dictionary<string, string> { ["tabDomain"] = "example.com" });
        var text = new SourceBadgeTextConverter();

        Assert.Equal("Web · Gemini", text.Convert(gemini, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("Web", text.Convert(edge, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("Web · ChatGPT", SourceBadge.Text(Event("chrome", new Dictionary<string, string> { ["tabDomain"] = "chatgpt.com" })));
        Assert.Equal("Web · Claude", SourceBadge.Text(Event("web", new Dictionary<string, string> { ["tabDomain"] = "claude.ai" })));
        Assert.Equal("Web · DeepSeek", SourceBadge.Text(Event("chrome", new Dictionary<string, string> { ["tabDomain"] = "chat.deepseek.com" })));
    }

    [Fact]
    public void Brushes_AreDistinctFromEachOther()
    {
        var brush = new SourceBadgeBrushConverter();
        var cursor = Stroke(brush, Event("cursor", null));
        var claude = Stroke(brush, Event("claude", null));
        var web = Stroke(brush, Event("chrome", new Dictionary<string, string> { ["tabDomain"] = "gemini.google.com" }));
        var workbuddy = Stroke(brush, Event("workbuddy", null));
        var opencode = Stroke(brush, Event("opencode", null));
        var codex = Stroke(brush, Event("codex", null));
        var antigravity = Stroke(brush, Event("antigravity", null));

        Assert.Equal(Color.FromRgb(0xA5, 0xB4, 0xFC), cursor);
        Assert.Equal(Color.FromRgb(0xFB, 0x92, 0x3C), claude);
        Assert.Equal(Color.FromRgb(0x22, 0xD3, 0xEE), web);
        Assert.Equal(Color.FromRgb(0x34, 0xD3, 0x99), workbuddy);
        Assert.Equal(Color.FromRgb(0x81, 0x8C, 0xF8), opencode);
        Assert.Equal(Color.FromRgb(0xF4, 0x72, 0xB6), codex);
        Assert.Equal(Color.FromRgb(0xE8, 0x79, 0xF9), antigravity);
        Assert.NotEqual(cursor, claude);
        Assert.NotEqual(codex, antigravity);
        Assert.NotEqual(opencode, antigravity);
        Assert.NotEqual(web, workbuddy);

        var fill = Assert.IsType<SolidColorBrush>(brush.Convert(Event("cursor", null), typeof(Brush), null, CultureInfo.InvariantCulture));
        Assert.Equal(0x55, fill.Color.A);
        Assert.Equal(cursor.R, fill.Color.R);
    }

    private static Color Stroke(SourceBadgeBrushConverter brush, AgentTaskEvent evt)
    {
        var painted = Assert.IsType<SolidColorBrush>(brush.Convert(evt, typeof(Brush), "stroke", CultureInfo.InvariantCulture));
        return painted.Color;
    }

    private static AgentTaskEvent Event(string sourceId, Dictionary<string, string>? payload)
    {
        return new AgentTaskEvent(
            "evt",
            sourceId,
            "ctx",
            "title",
            null,
            AgentTaskState.Completed,
            At,
            "workspace",
            payload ?? new Dictionary<string, string>());
    }
}
