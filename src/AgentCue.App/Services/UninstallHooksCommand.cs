using System.Diagnostics;
using System.IO;
using AgentCue.Collectors.Hooks;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Storage;

namespace AgentCue.App.Services;

/// <summary>
/// <c>--uninstall-hooks</c> 无窗体子命令：卸载前把 AgentCue 挂进外部工具的钩子全部摘掉。
/// <para>
/// 存在意义：卸载会删除 <c>AgentCue.App.exe</c>，若 Cursor / Claude / Codex / OpenCode
/// 里仍保留指向它的命令，每次任务完成都会尝试启动一个不存在的程序
/// （OpenCode 甚至会因 spawn ENOENT 抛未捕获异常）。
/// </para>
/// <para>
/// 只移除带 AgentCue 标识的条目（<see cref="AgentHookIntegrator.IsAgentCueCommand"/> /
/// <see cref="OpenCodeHookAdapter.ManagedMarker"/>），用户自有配置一字不改。
/// 任何异常都在内部吞掉：清理失败也绝不能让卸载卡住。
/// </para>
/// </summary>
public static class UninstallHooksCommand
{
    public const string Flag = "--uninstall-hooks";

    public static bool IsInvocation(IReadOnlyList<string> args)
    {
        return args.Any(arg => arg.Equals(Flag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 执行清理。始终返回 0：卸载流程不应因清理失败而中断。
    /// </summary>
    public static int Run(string? executableDirectory = null)
    {
        try
        {
            // 用安装目录下的 exe 路径来判定"哪些是我写的"，而不是当前进程路径，
            // 避免用户把 exe 拷贝到别处后清理逻辑漏判。
            var root = string.IsNullOrWhiteSpace(executableDirectory)
                ? AppPaths.Current.ExecutableDirectory
                : executableDirectory;
            var exe = Path.Combine(root, "AgentCue.App.exe");
            if (!File.Exists(exe))
            {
                exe = Environment.ProcessPath ?? exe;
            }

            var integrator = new AgentHookIntegrator(
                exe,
                log: message => DiagnosticLog.Write("hook-cleanup", message),
                diagnosticsEnabled: true);
            var results = integrator.RemoveAll();
            foreach (var result in results)
            {
                DiagnosticLog.Write("hook-cleanup", result);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] uninstall hook cleanup failed: " + ex);
            DiagnosticLog.Write("hook-cleanup", "failed: " + ex.GetType().Name + ": " + ex.Message);
        }

        return 0;
    }
}
