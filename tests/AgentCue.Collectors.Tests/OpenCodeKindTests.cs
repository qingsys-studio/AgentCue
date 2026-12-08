using AgentCue.Collectors.Hooks;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// OpenCode 插件的"等待确认"语义对齐：
/// <list type="bullet">
///   <item><c>permission.asked</c> 必须携带 <c>--kind action-required</c>。</item>
///   <item>完成类事件保持默认 <c>completed</c>（不传 <c>--kind</c>）。</item>
///   <item>缺失可执行文件时不得抛未捕获异常（异步 ENOENT 由插件兜住）。</item>
/// </list>
/// 纯字符串与临时目录断言，绝不触碰真实 OpenCode 配置。
/// </summary>
public class OpenCodeKindTests
{
    [Fact]
    public void PermissionAsked_PassesActionRequiredKind()
    {
        var source = Adapter().BuildPluginSource();

        Assert.Contains("\"--kind\", \"action-required\"", source, StringComparison.Ordinal);
        // 必须与 permission.asked 分支绑定，而不是挂在完成事件上。
        var permissionBranch = ExtractBranch(source, "permission.asked");
        Assert.Contains("--kind", permissionBranch, StringComparison.Ordinal);
        Assert.Contains(AgentTaskKind.ActionRequired, permissionBranch, StringComparison.Ordinal);
        Assert.Contains("--title", permissionBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletionEvents_DoNotSetKind()
    {
        var source = Adapter().BuildPluginSource();
        var completionBranch = ExtractBranch(source, "COMPLETION_EVENTS.has(name)");

        Assert.Contains("notifyAgentCue(workspace, null)", completionBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("--kind", completionBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void Plugin_KeepsAsyncEnoentGuard()
    {
        var source = Adapter().BuildPluginSource();

        // 可执行文件被移动/卸载时，spawn 的 ENOENT 是异步 error 事件；
        // 必须有显式监听器，否则会逃逸成未捕获异常把 OpenCode 自身拖崩。
        Assert.Contains("child.on(\"error\", () => {})", source, StringComparison.Ordinal);
        Assert.Contains("typeof child.on === \"function\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingExecutable_DoesNotThrowAndReportsNotFoundOrError()
    {
        using var temp = new TempDir();
        // 完全不存在 OpenCode 目录：应安静地报 not-found，不得抛异常。
        var adapter = new OpenCodeHookAdapter(
            Path.Combine(temp.Path, "does", "not", "exist", "AgentCue.App.exe"),
            temp.Path,
            log: _ => { });

        Assert.Equal(OpenCodeHookAdapter.NotFoundResult, adapter.Run());
    }

    [Fact]
    public void MissingExecutable_StillWritesPluginWithoutThrowing()
    {
        using var temp = new TempDir();
        var configDir = Path.Combine(temp.Path, ".config", "opencode");
        Directory.CreateDirectory(configDir);

        var exe = Path.Combine(temp.Path, "uninstalled", "AgentCue.App.exe");
        var adapter = new OpenCodeHookAdapter(exe, temp.Path, log: _ => { });

        // 写入只是生成文件内容，不要求 exe 真实存在。
        Assert.Equal(OpenCodeHookAdapter.OkResult, adapter.Run());
        Assert.True(File.Exists(adapter.PluginPath));

        var content = File.ReadAllText(adapter.PluginPath);
        Assert.StartsWith(OpenCodeHookAdapter.ManagedMarker, content, StringComparison.Ordinal);
        Assert.Contains(AgentTaskKind.ActionRequired, content, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoveAll_StillDeletesManagedPluginOnly()
    {
        using var temp = new TempDir();
        var configDir = Path.Combine(temp.Path, ".config", "opencode");
        var plugins = Path.Combine(configDir, "plugins");
        Directory.CreateDirectory(plugins);
        var userPlugin = Path.Combine(plugins, "user-owned.js");
        File.WriteAllText(userPlugin, "export const User = 1;\n");

        var adapter = new OpenCodeHookAdapter(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, log: _ => { });
        Assert.Equal(OpenCodeHookAdapter.OkResult, adapter.Run());
        Assert.True(File.Exists(adapter.PluginPath));

        Assert.True(adapter.RemoveAll());
        Assert.False(File.Exists(adapter.PluginPath));
        Assert.True(File.Exists(userPlugin));
        Assert.Equal("export const User = 1;\n", File.ReadAllText(userPlugin));
    }

    /// <summary>截取某个分支附近的源码片段，用于断言"语义挂在正确的分支上"。</summary>
    private static string ExtractBranch(string source, string marker)
    {
        var index = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, "插件源码缺少分支标记: " + marker);
        var length = Math.Min(320, source.Length - index);
        return source.Substring(index, length);
    }

    private static OpenCodeHookAdapter Adapter()
    {
        return new OpenCodeHookAdapter(
            @"C:\Apps\AgentCue\AgentCue.App.exe",
            @"C:\Users\someone",
            log: _ => { },
            permissionTitle: "OpenCode 等待确认");
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                AppContext.BaseDirectory, "agentcue-opencode-kind", Guid.NewGuid().ToString("N"));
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
