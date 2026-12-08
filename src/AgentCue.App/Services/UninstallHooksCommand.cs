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
    /// <param name="executableDirectory">安装目录（用于识别"哪些钩子是我写的"）。</param>
    /// <param name="userProfile">
    /// 用户主目录。生产环境留 <c>null</c> 即取真实 <see cref="Environment.SpecialFolder.UserProfile"/>；
    /// <b>测试必须显式传入沙箱目录</b>，否则清理会作用于真实 <c>~/.claude</c> 等配置。
    /// </param>
    /// <param name="diagnosticsEnabled">
    /// 是否写诊断日志。测试必须传 <c>false</c>，避免向真实
    /// <c>%LOCALAPPDATA%\AgentCue\data\diagnostics.log</c> 落盘。
    /// </param>
    public static int Run(
        string? executableDirectory = null,
        string? userProfile = null,
        bool diagnosticsEnabled = true)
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

            // 日志委托按开关分流：关闭时给空委托，连 DiagnosticLog 的路径解析都不触发。
            Action<string> log = diagnosticsEnabled
                ? message => DiagnosticLog.Write("hook-cleanup", message)
                : _ => { };

            var integrator = new AgentHookIntegrator(
                exe,
                userProfile,
                log: log,
                diagnosticsEnabled: diagnosticsEnabled);
            var results = integrator.RemoveAll();
            if (!diagnosticsEnabled)
            {
                return 0;
            }

            foreach (var result in results)
            {
                DiagnosticLog.Write("hook-cleanup", result);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AgentCue] uninstall hook cleanup failed: " + ex);
            DiagnosticLog.Write(
                "hook-cleanup",
                "failed: " + ex.GetType().Name + ": " + ex.Message,
                diagnosticsEnabled);
        }

        return 0;
    }
}
