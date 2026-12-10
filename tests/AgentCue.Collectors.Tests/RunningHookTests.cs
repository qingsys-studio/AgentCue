using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 三端 running 钩子的写入与卸载。全部落在临时目录，不碰真实用户配置。
/// </summary>
public class RunningHookTests
{
    [Fact]
    public void Claude_WritesNestedRunningAndStopFailure_AndKeepsUserHooks()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, """
            {
              "model": "keep-model",
              "hooks": {
                "UserPromptSubmit": [
                  { "hooks": [ { "type": "command", "command": "echo user-prompt" } ] }
                ]
              }
            }
            """);

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:ok", integrator.RunAll());

        var hooks = JsonNode.Parse(File.ReadAllText(settings))!["hooks"]!.AsObject();
        Assert.Equal("keep-model", JsonNode.Parse(File.ReadAllText(settings))!["model"]!.GetValue<string>());

        var running = NestedCommand(hooks, AgentHookIntegrator.UserPromptSubmitKey, 1);
        Assert.Contains("--kind " + AgentTaskKind.Running, running, StringComparison.Ordinal);
        Assert.Contains("--route terminal", running, StringComparison.Ordinal);
        Assert.Contains("echo user-prompt", File.ReadAllText(settings), StringComparison.Ordinal);

        var failure = NestedCommand(hooks, AgentHookIntegrator.StopFailureKey, 0);
        Assert.Contains("--kind " + AgentTaskKind.ActionRequired, failure, StringComparison.Ordinal);
        Assert.DoesNotContain("matcher", hooks[AgentHookIntegrator.StopFailureKey]![0]!.ToJsonString(), StringComparison.Ordinal);

        var stable = File.ReadAllText(settings);
        Assert.Contains("claude:ok", integrator.RunAll());
        Assert.Equal(stable, File.ReadAllText(settings));
    }

    [Fact]
    public void Claude_RemoveAll_ClearsRunningHooks_AndKeepsUserEntries()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        File.WriteAllText(settings, """{ "hooks": {} }""");
        Assert.Contains("claude:ok", integrator.RunAll());
        var written = JsonNode.Parse(File.ReadAllText(settings))!.AsObject();
        var userPrompt = written["hooks"]![AgentHookIntegrator.UserPromptSubmitKey]!.AsArray();
        userPrompt.Add(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject
            {
                ["type"] = "command",
                ["command"] = "echo keep-user"
            })
        });
        File.WriteAllText(settings, written.ToJsonString());

        Assert.Contains("claude:removed", integrator.RemoveAll());
        var hooks = JsonNode.Parse(File.ReadAllText(settings))!["hooks"]!.AsObject();
        Assert.Empty(hooks[AgentHookIntegrator.StopFailureKey]!.AsArray());
        var remaining = hooks[AgentHookIntegrator.UserPromptSubmitKey]!.AsArray();
        Assert.Contains("echo keep-user", remaining.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("--emit", remaining.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cursor_WritesAndRemovesBeforeSubmitPrompt_KeepingUserCommands()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooksPath = Path.Combine(cursor, "hooks.json");
        File.WriteAllText(hooksPath, """
            {
              "version": 1,
              "hooks": {
                "beforeSubmitPrompt": [
                  { "command": "echo keep-cursor" }
                ]
              }
            }
            """);

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("cursor:ok", integrator.RunAll());

        var hooks = JsonNode.Parse(File.ReadAllText(hooksPath))!["hooks"]!.AsObject();
        var running = hooks[AgentHookIntegrator.BeforeSubmitPromptKey]!.AsArray()
            .Select(node => node!["command"]!.GetValue<string>())
            .ToArray();
        Assert.Contains(running, command => command.Contains("--kind " + AgentTaskKind.Running, StringComparison.Ordinal)
            && command.Contains("--route workspace", StringComparison.Ordinal)
            && command.Contains("--window-hint Cursor", StringComparison.Ordinal));
        Assert.Contains("echo keep-cursor", running);

        var stop = hooks["stop"]!.AsArray()[0]!["command"]!.GetValue<string>();
        Assert.DoesNotContain("--kind running", stop, StringComparison.Ordinal);

        Assert.Contains("cursor:removed", integrator.RemoveAll());
        var after = JsonNode.Parse(File.ReadAllText(hooksPath))!["hooks"]!.AsObject();
        var left = after[AgentHookIntegrator.BeforeSubmitPromptKey]!.AsArray();
        Assert.Equal("echo keep-cursor", Assert.Single(left)!["command"]!.GetValue<string>());
        Assert.False(after.ContainsKey("stop") && after["stop"]!.AsArray().Count > 0
            && after["stop"]!.ToJsonString().Contains("--emit", StringComparison.Ordinal));
    }

    [Fact]
    public void OpenCode_PluginCapturesBusy_AndKeepsEnoentGuard()
    {
        var source = new OpenCodeHookAdapter(
            @"C:\Apps\AgentCue\AgentCue.App.exe",
            @"C:\Users\someone",
            log: _ => { }).BuildPluginSource();

        Assert.Contains("session.busy", source, StringComparison.Ordinal);
        Assert.Contains("session.status", source, StringComparison.Ordinal);
        Assert.Contains("isSessionBusy", source, StringComparison.Ordinal);
        Assert.Contains("\"--kind\", \"running\"", source, StringComparison.Ordinal);
        Assert.Contains("child.on(\"error\", () => {})", source, StringComparison.Ordinal);
        Assert.StartsWith(OpenCodeHookAdapter.ManagedMarker, source, StringComparison.Ordinal);

        var completion = source[(source.IndexOf("COMPLETION_EVENTS.has(name)", StringComparison.Ordinal))..];
        Assert.Contains("notifyAgentCue(workspace, null)", completion, StringComparison.Ordinal);
        Assert.DoesNotContain("--kind", completion[..Math.Min(180, completion.Length)], StringComparison.Ordinal);
    }

    private static string NestedCommand(JsonObject hooks, string key, int index)
    {
        return hooks[key]![index]!["hooks"]![0]!["command"]!.GetValue<string>();
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agentcue-running-hooks", Guid.NewGuid().ToString("N"));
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
