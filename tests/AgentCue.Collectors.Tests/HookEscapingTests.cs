using AgentCue.Collectors.Hooks;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 外部工具命令字符串的转义正确性：安装路径可能含空格、中文、单双引号、反斜杠。
/// 全部为纯字符串断言，不触碰文件系统。
/// </summary>
public class HookEscapingTests
{
    [Theory]
    [InlineData("C:\\Apps\\AgentCue.App.exe", "C:\\\\Apps\\\\AgentCue.App.exe")]
    [InlineData("C:\\Users\\John Doe\\App Data\\AgentCue.App.exe", "C:\\\\Users\\\\John Doe\\\\App Data\\\\AgentCue.App.exe")]
    [InlineData("C:\\Users\\张三 的空间\\AgentCue.App.exe", "C:\\\\Users\\\\张三 的空间\\\\AgentCue.App.exe")]
    [InlineData("C:\\Users\\O'Brien\\AgentCue.App.exe", "C:\\\\Users\\\\O'Brien\\\\AgentCue.App.exe")]
    public void EscapeTomlBasicString_EscapesBackslashesAndPreservesUnicode(string input, string expected)
    {
        Assert.Equal(expected, AgentHookIntegrator.EscapeTomlBasicString(input));
    }

    [Fact]
    public void EscapeTomlBasicString_EscapesDoubleQuotes()
    {
        Assert.Equal("C:\\\\odd\\\"name\\\"", AgentHookIntegrator.EscapeTomlBasicString("C:\\odd\"name\""));
    }

    [Fact]
    public void EscapeTomlBasicString_EscapesControlCharacters()
    {
        Assert.Equal("a\\tb\\nc\\\\", AgentHookIntegrator.EscapeTomlBasicString("a\tb\nc\\"));
        Assert.Equal("\\u0001", AgentHookIntegrator.EscapeTomlBasicString("\u0001"));
    }

    /// <summary>
    /// 关键回归：用户名含单引号（O'Brien）时，旧版单引号字面量会把 TOML 语句截断
    /// （tomllib 报 Unclosed array）。改用基本字符串后必须仍然成对闭合。
    /// </summary>
    [Fact]
    public void CodexNotify_WithSingleQuoteInPath_StaysWellFormed()
    {
        using var temp = new EscapingTempDir();
        var codex = Path.Combine(temp.Path, ".codex");
        Directory.CreateDirectory(codex);
        var config = Path.Combine(codex, "config.toml");
        File.WriteAllText(config, "model = \"gpt\"\n");

        var exe = Path.Combine(temp.Path, "O'Brien 的空间", "AgentCue.App.exe");
        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("codex:ok", integrator.RunAll());

        var notifyLine = File.ReadAllText(config)
            .Split('\n')
            .Single(line => line.TrimStart().StartsWith("notify", StringComparison.Ordinal));

        // 基本字符串以 " 开头结尾，且不含裸露的单引号包裹的路径。
        Assert.Contains("notify = [\"", notifyLine, StringComparison.Ordinal);
        Assert.DoesNotContain("= ['", notifyLine, StringComparison.Ordinal);
        // 引号必须成对（偶数个未转义的双引号）。
        var unescapedQuotes = 0;
        for (var i = 0; i < notifyLine.Length; i++)
        {
            if (notifyLine[i] != '"')
            {
                continue;
            }

            var escaped = i > 0 && notifyLine[i - 1] == '\\';
            if (!escaped)
            {
                unescapedQuotes++;
            }
        }

        Assert.Equal(0, unescapedQuotes % 2);
        // 路径里的反斜杠必须全部翻倍。
        Assert.Contains("O'Brien 的空间\\\\AgentCue.App.exe", notifyLine, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenCodePlugin_RegistersAsyncErrorListener()
    {
        var adapter = new OpenCodeHookAdapter(
            @"C:\Apps\AgentCue.App.exe",
            @"C:\Users\someone",
            log: _ => { });
        var source = adapter.BuildPluginSource();

        // P0-1 回归：必须有异步 error 监听，否则 spawn ENOENT 会逃逸成未捕获异常。
        Assert.Contains("child.on(\"error\"", source, StringComparison.Ordinal);
        Assert.Contains("typeof child.on === \"function\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenCodePlugin_EscapesWindowsPathAndPermissionTitle()
    {
        var adapter = new OpenCodeHookAdapter(
            @"C:\Users\张三 的空间\AgentCue.App.exe",
            @"C:\Users\someone",
            log: _ => { },
            permissionTitle: "OpenCode 等待确认 \"带引号\"");
        var source = adapter.BuildPluginSource();

        Assert.Contains("C:\\\\Users\\\\张三 的空间\\\\AgentCue.App.exe", source, StringComparison.Ordinal);
        Assert.Contains("\\\"带引号\\\"", source, StringComparison.Ordinal);
        Assert.StartsWith("// Managed by AgentCue", source, StringComparison.Ordinal);
    }

    private sealed class EscapingTempDir : IDisposable
    {
        public EscapingTempDir()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "agentcue-escape", Guid.NewGuid().ToString("N"));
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
