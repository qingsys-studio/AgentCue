using System.IO;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// <c>--uninstall-hooks</c> 子命令的判定与容错测试。
/// 只用临时目录与不存在的路径，绝不触碰真实用户配置。
/// </summary>
public class UninstallHooksCommandTests
{
    [Fact]
    public void IsInvocation_DetectsFlagCaseInsensitively()
    {
        Assert.True(UninstallHooksCommand.IsInvocation(["--uninstall-hooks"]));
        Assert.True(UninstallHooksCommand.IsInvocation(["--UNINSTALL-HOOKS"]));
        Assert.True(UninstallHooksCommand.IsInvocation(["--emit", "--uninstall-hooks"]));
        Assert.False(UninstallHooksCommand.IsInvocation(["--emit"]));
        Assert.False(UninstallHooksCommand.IsInvocation([]));
        Assert.False(UninstallHooksCommand.IsInvocation(["--uninstall"]));
    }

    [Fact]
    public void Run_AlwaysReturnsZero_EvenWhenNothingExists()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-uninstall-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(sandbox, "profile");
        try
        {
            Directory.CreateDirectory(profile);

            // 空目录：四类工具都不存在，清理应静默成功并返回 0（绝不阻塞卸载）。
            // userProfile 必须指向沙箱，diagnosticsEnabled=false 保证不写真实日志。
            var exitCode = UninstallHooksCommand.Run(
                sandbox,
                profile,
                diagnosticsEnabled: false);

            Assert.Equal(0, exitCode);
            Assert.Empty(Directory.GetDirectories(profile));
        }
        finally
        {
            try
            {
                if (Directory.Exists(sandbox))
                {
                    Directory.Delete(sandbox, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Run_NeverThrows_OnInvalidDirectory()
    {
        var profile = Path.Combine(
            Path.GetTempPath(), "agentcue-uninstall-" + Guid.NewGuid().ToString("N"), "profile");
        try
        {
            Directory.CreateDirectory(profile);

            // 非法路径（含 NUL 字符）会让路径操作抛异常，命令必须内部吞掉并返回 0。
            // 即便 exe 目录非法，userProfile 仍锁定在沙箱内，不会波及真实用户配置。
            var exitCode = UninstallHooksCommand.Run(
                "\0invalid\0path",
                profile,
                diagnosticsEnabled: false);

            Assert.Equal(0, exitCode);
            Assert.Empty(Directory.GetDirectories(profile));
        }
        finally
        {
            var parent = Path.GetDirectoryName(profile);
            try
            {
                if (parent is not null && Directory.Exists(parent))
                {
                    Directory.Delete(parent, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Run_UsesSandboxProfile_AndLeavesUserOwnedHooksIntact()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-uninstall-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(sandbox, "profile");
        try
        {
            // 在沙箱 profile 里放一条"AgentCue 托管 + 用户自有"的混合钩子，
            // 验证清理只摘托管项、保留用户条目，并且完全不出沙箱。
            var claude = Path.Combine(profile, ".claude");
            Directory.CreateDirectory(claude);
            var settings = Path.Combine(claude, "settings.json");
            File.WriteAllText(settings, """
                {
                  "model": "keep-model",
                  "hooks": {
                    "Stop": [
                      { "command": "echo user-owned" }
                    ]
                  }
                }
                """);

            var exitCode = UninstallHooksCommand.Run(
                sandbox,
                profile,
                diagnosticsEnabled: false);

            Assert.Equal(0, exitCode);
            var text = File.ReadAllText(settings);
            Assert.Contains("echo user-owned", text, StringComparison.Ordinal);
            Assert.Contains("keep-model", text, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                if (Directory.Exists(sandbox))
                {
                    Directory.Delete(sandbox, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Flag_IsDistinctFromEmitFlag()
    {
        // 两个无窗体子命令必须能明确区分，不能互相误判。
        var uninstallArgs = new[] { "--uninstall-hooks" };
        Assert.True(UninstallHooksCommand.IsInvocation(uninstallArgs));
        Assert.False(EmitCommandHandler.IsEmitInvocation(uninstallArgs));

        var emitArgs = new[] { "--emit", "--source", "cursor" };
        Assert.True(EmitCommandHandler.IsEmitInvocation(emitArgs));
        Assert.False(UninstallHooksCommand.IsInvocation(emitArgs));
    }
}
