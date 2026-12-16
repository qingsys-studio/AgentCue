using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;

namespace AgentCue.Collectors.Tests;

public class AgentHookIntegratorTests
{
    [Theory]
    [InlineData("\"AgentCue.App.exe\" --emit --source cursor", true)]
    [InlineData("notify-agentcue.ps1", true)]
    [InlineData("custom-tool --emit --source notes", false)]
    [InlineData("echo --emit", false)]
    [InlineData("AgentCue.App.exe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAgentCueCommand_RequiresMarkerAndEmit(string? command, bool expected)
    {
        Assert.Equal(expected, AgentHookIntegrator.IsAgentCueCommand(command));
    }

    [Fact]
    public void RemoveAll_KeepsUserCommandThatOnlyHasEmit()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");
        File.WriteAllText(hooks, """
            {
              "version": 1,
              "hooks": {
                "stop": [
                  { "command": "\"AgentCue.App.exe\" --emit --source cursor --route workspace" },
                  { "command": "custom-tool --emit --source notes" }
                ]
              }
            }
            """);

        var results = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { }).RemoveAll();

        Assert.Contains("cursor:removed", results);
        var text = File.ReadAllText(hooks);
        Assert.Contains("custom-tool --emit --source notes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentCue.App.exe", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CursorHook_MigratesLegacyScriptToEmit()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");
        File.WriteAllText(hooks, """
            {
              "version": 1,
              "hooks": {
                "stop": [
                  { "command": "powershell.exe -File \"E:\\old\\scripts\\notify-agentcue.ps1\" -SourceId cursor" },
                  { "command": "echo keep-me" }
                ]
              }
            }
            """);

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        var results = integrator.RunAll();

        Assert.Contains("cursor:ok", results);
        var merged = File.ReadAllText(hooks);
        Assert.Contains("echo keep-me", merged, StringComparison.Ordinal);
        Assert.DoesNotContain("notify-agentcue.ps1", merged, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--emit", merged, StringComparison.Ordinal);
        Assert.True(File.Exists(hooks + AgentHookIntegrator.BackupSuffix));

        var stop = JsonNode.Parse(merged)!["hooks"]!["stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        var command = stop[0]!["command"]!.GetValue<string>();
        Assert.StartsWith("\"" + exe + "\"", command, StringComparison.Ordinal);
        Assert.Contains("--source cursor", command, StringComparison.Ordinal);
        Assert.Contains("--window-hint Cursor", command, StringComparison.Ordinal);

        var stable = File.ReadAllText(hooks);
        Assert.Contains("cursor:ok", integrator.RunAll());
        Assert.Equal(stable, File.ReadAllText(hooks));
    }

    [Fact]
    public void ClaudeHook_OnlyWhenDirectoryExists()
    {
        using var temp = new TempDir();
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:skipped", integrator.RunAll());

        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        Assert.Contains("claude:ok", integrator.RunAll());
        var settings = Path.Combine(claude, "settings.json");
        Assert.True(File.Exists(settings));

        // 官方结构：hooks.Stop -> [ { hooks: [ { type, command } ] } ]
        var hooks = JsonNode.Parse(File.ReadAllText(settings))!["hooks"]!.AsObject();
        Assert.Null(hooks["stop"]);
        var stop = hooks[AgentHookIntegrator.StopKey]!.AsArray();
        var command = stop[0]!["hooks"]![0]!["command"]!.GetValue<string>();
        Assert.Contains("--route terminal", command, StringComparison.Ordinal);
        Assert.DoesNotContain("--window-hint", command, StringComparison.Ordinal);
        Assert.Contains(AgentHookIntegrator.NotificationKey, hooks.Select(pair => pair.Key));
    }

    [Fact]
    public void ClaudeHook_MigratesLegacyAppWindowRouteToTerminal()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 旧版本写入的是扁平条目 + app-window 路由，必须升级为官方嵌套 + terminal。
        File.WriteAllText(settings, """
            {
              "hooks": {
                "stop": [
                  { "command": "\"E:\\old\\AgentCue.App.exe\" --emit --source claude --route app-window --window-hint WindowsTerminal" },
                  { "command": "echo keep-me" }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:ok", integrator.RunAll());

        var merged = File.ReadAllText(settings);
        Assert.Contains("--route terminal", merged, StringComparison.Ordinal);
        Assert.DoesNotContain("app-window", merged, StringComparison.Ordinal);
        Assert.Contains("echo keep-me", merged, StringComparison.Ordinal);

        // 小写 stop 里的 AgentCue 条目被迁走，用户条目留在原处；规范条目在大写 Stop 下。
        var hooks = JsonNode.Parse(merged)!["hooks"]!.AsObject();
        var legacy = hooks["stop"]!.AsArray();
        Assert.Equal("echo keep-me", Assert.Single(legacy)!["command"]!.GetValue<string>());

        var stop = hooks[AgentHookIntegrator.StopKey]!.AsArray();
        var entry = Assert.Single(stop)!;
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal",
            entry["hooks"]![0]!["command"]!.GetValue<string>());

        // 幂等：再次运行结果稳定。
        var stable = File.ReadAllText(settings);
        Assert.Contains("claude:ok", integrator.RunAll());
        Assert.Equal(stable, File.ReadAllText(settings));
    }

    [Fact]
    public void CodexNotify_SkipsWhenUserHasCustomNotify()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        File.WriteAllText(config, "notify = [\"my-own-notifier\", \"--flag\"]\nmodel = \"gpt\"\n");

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        var results = integrator.RunAll();

        Assert.Contains("codex:skipped", results);
        Assert.Contains("my-own-notifier", File.ReadAllText(config), StringComparison.Ordinal);
        Assert.False(File.Exists(config + AgentHookIntegrator.BackupSuffix));
    }

    [Fact]
    public void CodexNotify_WrittenWhenAbsent()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        File.WriteAllText(config, "model = \"gpt\"\n");

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("codex:ok", integrator.RunAll());

        var text = File.ReadAllText(config);
        Assert.Contains("model = \"gpt\"", text, StringComparison.Ordinal);
        Assert.Contains("notify = [", text, StringComparison.Ordinal);
        Assert.Contains("--source", text, StringComparison.Ordinal);
        Assert.Contains("\"--route\", \"terminal\"", text, StringComparison.Ordinal);
        // 路径必须转义成 TOML 基本字符串（反斜杠翻倍），否则解析会失败。
        Assert.Contains(exe.Replace("\\", "\\\\", StringComparison.Ordinal), text, StringComparison.Ordinal);

        var stable = File.ReadAllText(config);
        Assert.Contains("codex:ok", integrator.RunAll());
        Assert.Equal(stable, File.ReadAllText(config));
    }

    [Fact]
    public void CodexNotify_MigratesLegacyAppWindowRouteToTerminal()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        // 旧版本由 AgentCue 写入的 app-window 路由。
        File.WriteAllText(
            config,
            "notify = ['C:\\Apps\\AgentCue.App.exe', '--emit', '--source', 'codex', '--route', 'app-window']\nmodel = \"gpt\"\n");

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        Assert.Contains("codex:ok", integrator.RunAll());

        var text = File.ReadAllText(config);
        Assert.Contains("\"--route\", \"terminal\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("app-window", text, StringComparison.Ordinal);
        Assert.Contains("model = \"gpt\"", text, StringComparison.Ordinal);

        // 迁移后只保留一条 notify，不重复追加。
        Assert.Equal(1, text.Split("notify =").Length - 1);
    }

    [Fact]
    public void OpenCodeHook_SkipsWhenNotInstalled()
    {
        using var temp = new TempDir();
        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });

        Assert.Contains("opencode:not-found", integrator.RunAll());
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".config", "opencode")));
    }

    [Fact]
    public void OpenCodeHook_WritesManagedPluginWhenConfigDirExists()
    {
        using var temp = new TempDir();
        var plugins = Path.Combine(temp.Path, ".config", "opencode", "plugins");
        Directory.CreateDirectory(plugins);
        // 用户自有插件：绝不能被改动。
        var userPlugin = Path.Combine(plugins, "my-own-plugin.js");
        File.WriteAllText(userPlugin, "export const Mine = 1;\n");

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("opencode:ok", integrator.RunAll());

        var plugin = Path.Combine(plugins, OpenCodeHookAdapter.PluginFileName);
        Assert.True(File.Exists(plugin));

        var content = File.ReadAllText(plugin);
        Assert.StartsWith(OpenCodeHookAdapter.ManagedMarker, content, StringComparison.Ordinal);
        Assert.Contains("--emit", content, StringComparison.Ordinal);
        Assert.Contains("--source\", \"opencode\"", content, StringComparison.Ordinal);
        Assert.Contains("\"--route\", \"terminal\"", content, StringComparison.Ordinal);
        Assert.Contains("session.idle", content, StringComparison.Ordinal);
        Assert.Contains("session.execution.succeeded", content, StringComparison.Ordinal);
        Assert.Contains("permission.asked", content, StringComparison.Ordinal);
        Assert.Contains("detached: true", content, StringComparison.Ordinal);
        Assert.Contains("windowsHide: true", content, StringComparison.Ordinal);
        // Windows 路径必须被转义成合法 JS 字符串。
        Assert.Contains(exe.Replace("\\", "\\\\", StringComparison.Ordinal), content, StringComparison.Ordinal);

        Assert.Equal("export const Mine = 1;\n", File.ReadAllText(userPlugin));
        Assert.True(OpenCodeHookAdapter.IsManagedFile(content));

        // 幂等：再次运行文件内容不变。
        Assert.Contains("opencode:ok", integrator.RunAll());
        Assert.Equal(content, File.ReadAllText(plugin));
    }

    [Fact]
    public void OpenCodeHook_CreatesConfigDirWhenOnlyShareDirExists()
    {
        using var temp = new TempDir();
        // 只存在数据目录：说明 OpenCode 装过，配置目录可以安全新建。
        Directory.CreateDirectory(Path.Combine(temp.Path, ".local", "share", "opencode"));

        var integrator = new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        Assert.Contains("opencode:ok", integrator.RunAll());

        var plugin = Path.Combine(temp.Path, ".config", "opencode", "plugins", OpenCodeHookAdapter.PluginFileName);
        Assert.True(File.Exists(plugin));
    }

    [Fact]
    public void OpenCodeHook_SelfHealsWhenExecutablePathChanges()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(Path.Combine(temp.Path, ".config", "opencode"));
        var plugin = Path.Combine(temp.Path, ".config", "opencode", "plugins", OpenCodeHookAdapter.PluginFileName);

        var oldExe = Path.Combine(temp.Path, "old", "AgentCue.App.exe");
        Assert.Contains("opencode:ok", new AgentHookIntegrator(oldExe, temp.Path, _ => { }).RunAll());
        Assert.Contains(oldExe.Replace("\\", "\\\\", StringComparison.Ordinal), File.ReadAllText(plugin), StringComparison.Ordinal);

        // 安装路径变化后，下一次启动必须自动把新路径写回插件。
        var newExe = Path.Combine(temp.Path, "new", "AgentCue.App.exe");
        Assert.Contains("opencode:ok", new AgentHookIntegrator(newExe, temp.Path, _ => { }).RunAll());

        var updated = File.ReadAllText(plugin);
        Assert.Contains(newExe.Replace("\\", "\\\\", StringComparison.Ordinal), updated, StringComparison.Ordinal);
        Assert.DoesNotContain(oldExe.Replace("\\", "\\\\", StringComparison.Ordinal), updated, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenCodeHook_HonorsXdgConfigHome()
    {
        using var temp = new TempDir();
        var xdg = Path.Combine(temp.Path, "xdg");
        Directory.CreateDirectory(Path.Combine(xdg, "opencode"));

        var adapter = new OpenCodeHookAdapter(
            Path.Combine(temp.Path, "AgentCue.App.exe"),
            temp.Path,
            xdg,
            log: _ => { });

        Assert.Equal(Path.Combine(xdg, "opencode"), adapter.ConfigDirectory);
        Assert.Equal(OpenCodeHookAdapter.OkResult, adapter.Run());
        Assert.True(File.Exists(Path.Combine(xdg, "opencode", "plugins", OpenCodeHookAdapter.PluginFileName)));
        // 不应在默认位置再写一份。
        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".config", "opencode")));
    }

    [Fact]
    public void JsString_EscapesWindowsBackslashes()
    {
        Assert.Equal("\"C:\\\\Program Files\\\\AgentCue\\\\AgentCue.App.exe\"",
            OpenCodeHookAdapter.JsString(@"C:\Program Files\AgentCue\AgentCue.App.exe"));
        Assert.Equal("\"say \\\"hi\\\"\"", OpenCodeHookAdapter.JsString("say \"hi\""));
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agentcue-hooks", Guid.NewGuid().ToString("N"));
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
