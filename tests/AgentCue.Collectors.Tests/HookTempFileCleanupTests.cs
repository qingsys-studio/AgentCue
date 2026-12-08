using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 原子写入失败时不得在用户目录留下 <c>.tmp</c> 残留（P1-5 回归）。
/// 全部在临时沙箱内进行，绝不触碰真实用户配置。
/// </summary>
public class HookTempFileCleanupTests
{
    [Fact]
    public void WriteJson_LeavesNoTempFile_WhenTargetIsReadOnly()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, """
            { "hooks": { "stop": [] } }
            """);

        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });

        try
        {
            // 只读目标：读取（File.ReadAllText）成功，写入（File.Move 覆盖）必然失败。
            // 这正好把执行推到 WriteTempThenMove 的 finally 分支。
            File.SetAttributes(settings, FileAttributes.ReadOnly);

            var results = integrator.RunAll();
            Assert.Contains("claude:error", results);

            // 关键断言：失败路径不得在用户目录留下 .tmp 残留。
            Assert.Empty(Directory.GetFiles(claude, "*.tmp"));
        }
        finally
        {
            File.SetAttributes(settings, FileAttributes.Normal);
        }
    }

    [Fact]
    public void WriteJson_LeavesNoTempFile_OnSuccessfulWrite()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        Assert.Empty(Directory.GetFiles(claude, "*.tmp"));
        Assert.Single(Directory.GetFiles(claude, "settings.json"));
    }

    [Fact]
    public void CodexWrite_LeavesNoTempFile()
    {
        using var temp = new TempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        File.WriteAllText(config, "model = \"gpt\"\n");

        Assert.Contains("codex:ok", new AgentHookIntegrator(
            Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { }).RunAll());

        Assert.Empty(Directory.GetFiles(codex, "*.tmp"));
        Assert.Contains("notify = [", File.ReadAllText(config), StringComparison.Ordinal);
    }

    [Fact]
    public void RemoveAll_LeavesNoTempFile()
    {
        using var temp = new TempDir();
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        var settings = Path.Combine(claude, "settings.json");
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Stop": [
                  { "hooks": [ { "type": "command", "command": "\"{{temp.Path.Replace("\\", "\\\\")}}\\AgentCue.App.exe\" --emit --source claude --route terminal" } ] }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(
            Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { });
        Assert.Contains("claude:removed", integrator.RemoveAll());

        Assert.Empty(Directory.GetFiles(claude, "*.tmp"));
        // 备份文件仍在（.bak 是设计行为，不是残留）。
        Assert.Single(Directory.GetFiles(claude, "settings.json.agentcue.bak"));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(settings))!["hooks"]![AgentHookIntegrator.StopKey]!.AsArray());
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                AppContext.BaseDirectory, "agentcue-tmpclean", Guid.NewGuid().ToString("N"));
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
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
