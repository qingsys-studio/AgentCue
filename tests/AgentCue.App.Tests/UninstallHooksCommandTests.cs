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
        try
        {
            Directory.CreateDirectory(sandbox);

            // 空目录：四类工具都不存在，清理应静默成功并返回 0（绝不阻塞卸载）。
            var exitCode = UninstallHooksCommand.Run(sandbox);

            Assert.Equal(0, exitCode);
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
        // 非法路径（含 NUL 字符）会让路径操作抛异常，命令必须内部吞掉并返回 0。
        var exitCode = UninstallHooksCommand.Run("\0invalid\0path");
        Assert.Equal(0, exitCode);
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
