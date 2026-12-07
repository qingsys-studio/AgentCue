using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 卸载清理（<see cref="AgentHookIntegrator.RemoveAll"/>）的隔离测试。
/// 全部在临时目录内进行，绝不触碰真实 %USERPROFILE%。
/// </summary>
public class HookRemovalTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agentcue-remove", Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Cursor_RemovesOnlyAgentCueEntries()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");
        var exe = Path.Combine(temp.Path, "Programs", "AgentCue", "AgentCue.App.exe");

        File.WriteAllText(hooks, $$"""
            {
              "version": 1,
              "hooks": {
                "stop": [
                  { "command": "\"{{exe.Replace("\\", "\\\\")}}\" --emit --source cursor --route workspace --window-hint Cursor" },
                  { "command": "echo keep-me" },
                  { "command": "prettier --write ." }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("cursor:removed", results);
        var stop = JsonNode.Parse(File.ReadAllText(hooks))!["hooks"]!["stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        var commands = stop.Select(node => node!["command"]!.GetValue<string>()).ToArray();
        Assert.Contains("echo keep-me", commands);
        Assert.Contains("prettier --write .", commands);
        Assert.DoesNotContain(commands, command => command.Contains("AgentCue.App.exe", StringComparison.Ordinal));

        // 清理是幂等的：再跑一次应是 clean。
        Assert.Contains("cursor:clean", integrator.RemoveAll());
    }

    [Fact]
    public void Cursor_KeepsOtherFieldsAndUserHooks()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");

        File.WriteAllText(hooks, """
            {
              "version": 2,
              "customSetting": "keep",
              "hooks": {
                "stop": [ { "command": "echo user-only" } ],
                "start": [ { "command": "echo on-start" } ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("cursor:clean", results);
        // 没有任何 AgentCue 条目时，文件必须原样不动。
        var root = JsonNode.Parse(File.ReadAllText(hooks))!;
        Assert.Equal(2, root["version"]!.GetValue<int>());
        Assert.Equal("keep", root["customSetting"]!.GetValue<string>());
        Assert.Single(root["hooks"]!["stop"]!.AsArray());
        Assert.Single(root["hooks"]!["start"]!.AsArray());
    }

    [Fact]
    public void Claude_RemovesAgentCue_AndHandlesUppercaseStop()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        File.WriteAllText(settings, $$"""
            {
              "permissions": { "defaultMode": "bypassPermissions" },
              "model": "keep-model",
              "hooks": {
                "Stop": [
                  { "command": "\"{{exe.Replace("\\", "\\\\")}}\" --emit --source claude --route terminal --window-hint WindowsTerminal" },
                  { "command": "echo user-hook" }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("claude:removed", results);
        var root = JsonNode.Parse(File.ReadAllText(settings))!;
        var stop = root["hooks"]!["Stop"]!.AsArray();
        Assert.Single(stop);
        Assert.Equal("echo user-hook", stop[0]!["command"]!.GetValue<string>());
        // 用户的权限与模型设置必须完好。
        Assert.Equal("bypassPermissions", root["permissions"]!["defaultMode"]!.GetValue<string>());
        Assert.Equal("keep-model", root["model"]!.GetValue<string>());
    }

    [Fact]
    public void Codex_RemovesAgentCueNotify_ButKeepsUserNotify()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        File.WriteAllText(
            config,
            "notify = [\"" + exe.Replace("\\", "\\\\") + "\", \"--emit\", \"--source\", \"codex\"]\nmodel = \"gpt\"\n");

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("codex:removed", results);
        var text = File.ReadAllText(config);
        Assert.DoesNotContain("notify", text, StringComparison.Ordinal);
        Assert.Contains("model = \"gpt\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Codex_KeepsUserDefinedNotify()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        var original = "notify = [\"my-own-notifier\", \"--flag\"]\nmodel = \"gpt\"\n";
        File.WriteAllText(config, original);

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("codex:clean", results);
        Assert.Equal(original, File.ReadAllText(config));
    }

    [Fact]
    public void OpenCode_RemovesManagedPlugin_ButKeepsUserPlugins()
    {
        using var temp = new TempDir();
        var configDir = Path.Combine(temp.Path, ".config", "opencode");
        var plugins = Path.Combine(configDir, "plugins");
        Directory.CreateDirectory(plugins);

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var userPlugin = Path.Combine(plugins, "my-own-plugin.js");
        File.WriteAllText(userPlugin, "export const Mine = 1;\n");

        // 先挂载，生成托管插件。
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("opencode:ok", integrator.RunAll());
        var managed = Path.Combine(plugins, OpenCodeHookAdapter.PluginFileName);
        Assert.True(File.Exists(managed));

        var results = integrator.RemoveAll();

        Assert.Contains("opencode:removed", results);
        Assert.False(File.Exists(managed));
        // 用户插件必须完好无损。
        Assert.True(File.Exists(userPlugin));
        Assert.Equal("export const Mine = 1;\n", File.ReadAllText(userPlugin));
    }

    [Fact]
    public void OpenCode_KeepsFileWithoutManagedMarker()
    {
        using var temp = new TempDir();
        var plugins = Path.Combine(temp.Path, ".config", "opencode", "plugins");
        Directory.CreateDirectory(plugins);
        var target = Path.Combine(plugins, OpenCodeHookAdapter.PluginFileName);
        // 同名但内容不是 AgentCue 生成：必须保留（防误删用户文件）。
        File.WriteAllText(target, "// user wrote this\nexport const X = 1;\n");

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        var results = integrator.RemoveAll();

        Assert.Contains("opencode:clean", results);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void RemoveAll_IsNoOpWhenNoToolDirectoriesExist()
    {
        using var temp = new TempDir();
        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });

        // 完全是空目录：四类工具都不存在，清理必须不抛异常且全部 clean。
        var results = integrator.RemoveAll();

        Assert.Equal(4, results.Count);
        Assert.All(results, result => Assert.EndsWith(":clean", result, StringComparison.Ordinal));
        Assert.Empty(Directory.GetDirectories(temp.Path));
    }

    [Fact]
    public void RemoveAll_WithCorruptJson_DoesNotThrow()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");
        File.WriteAllText(hooks, "{ this is not valid json ");

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        var results = integrator.RemoveAll();

        // 损坏的文件不清理、不崩溃，原样保留给用户处理。
        Assert.Contains("cursor:clean", results);
        Assert.Equal("{ this is not valid json ", File.ReadAllText(hooks));
    }
}
