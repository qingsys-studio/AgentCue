using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// Antigravity 钩子只写在注入的 userProfile 里，不碰真实用户目录。
/// </summary>
public class AntigravityHookTests
{
    [Fact]
    public void MissingInstall_SkipsWithoutCreatingGeminiDirectory()
    {
        using var temp = new TempDir();
        var integrator = new AgentHookIntegrator(Exe(temp), temp.Path, _ => { });

        Assert.Contains("antigravity:skipped", integrator.RunAll());
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".gemini")));
        Assert.Contains("antigravity:clean", integrator.RemoveAll());
    }

    [Fact]
    public void AppDataInstall_WritesRunningAndCompleted_AndSecondRunIsIdempotent()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(Path.Combine(temp.Path, "AppData", "Roaming", "Antigravity"));
        var integrator = new AgentHookIntegrator(Exe(temp), temp.Path, _ => { });

        Assert.Contains("antigravity:ok", integrator.RunAll());

        var path = integrator.AntigravityHooksPath;
        Assert.True(File.Exists(path));
        var first = File.ReadAllText(path);
        var root = JsonNode.Parse(first)!.AsObject();
        var hook = root[AgentHookIntegrator.AntigravityHookName]!.AsObject();
        var running = hook["PreInvocation"]![0]!["command"]!.GetValue<string>();
        var completed = hook["Stop"]![0]!["command"]!.GetValue<string>();

        Assert.Equal(integrator.BuildAntigravityRunningCommand(), running);
        Assert.Equal(integrator.BuildAntigravityCompletedCommand(), completed);
        Assert.Contains("--source antigravity", running, StringComparison.Ordinal);
        Assert.Contains("--route workspace", running, StringComparison.Ordinal);
        Assert.Contains("--window-hint Antigravity", running, StringComparison.Ordinal);
        Assert.Contains("--kind " + AgentTaskKind.Running, running, StringComparison.Ordinal);
        Assert.DoesNotContain("--kind", completed, StringComparison.Ordinal);

        var before = File.GetLastWriteTimeUtc(path);
        Assert.Contains("antigravity:ok", integrator.RunAll());
        Assert.Equal(first, File.ReadAllText(path));
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void RemoveAll_DropsOnlyAgentCueEntries()
    {
        using var temp = new TempDir();
        var config = Path.Combine(temp.Path, ".gemini", "config");
        Directory.CreateDirectory(config);
        var path = Path.Combine(config, "hooks.json");
        File.WriteAllText(path, """
            {
              "safety-gate": {
                "PreToolUse": [ { "command": "./scripts/safety-check.sh" } ]
              },
              "agentcue": {
                "PreInvocation": [ { "type": "command", "command": "\"AgentCue.App.exe\" --emit --source antigravity" } ],
                "Stop": [ { "type": "command", "command": "echo keep-user" } ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(Exe(temp), temp.Path, _ => { });
        Assert.Contains("antigravity:removed", integrator.RemoveAll());

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.NotNull(root["safety-gate"]);
        var hook = root["agentcue"]!.AsObject();
        Assert.False(hook.ContainsKey("PreInvocation"));
        Assert.Equal("echo keep-user", hook["Stop"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void FallbackTitle_IsNotANewTopLevelJsonField()
    {
        var evt = new AgentTaskEvent(
            "evt",
            "antigravity",
            "ctx",
            "任务已完成",
            null,
            AgentTaskState.Completed,
            DateTimeOffset.Parse("2026-12-10T10:39:29Z"),
            "workspace",
            new Dictionary<string, string> { [AgentTaskEvent.TitleFallbackKey] = AgentTaskKind.Completed });

        Assert.Equal(AgentTaskKind.Completed, evt.FallbackTitleKind);
        var json = JsonSerializer.Serialize(evt);
        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("FallbackTitleKind", out _));
        Assert.False(document.RootElement.TryGetProperty("IsSystemFallbackTitle", out _));
        Assert.Equal("completed", document.RootElement.GetProperty("RoutePayload").GetProperty("titleFallback").GetString());
    }

    private static string Exe(TempDir temp) => Path.Combine(temp.Path, "AgentCue.App.exe");

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agentcue-antigravity", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
