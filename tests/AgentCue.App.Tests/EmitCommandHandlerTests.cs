using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Engine;
using AgentCue.App.Services;
using AgentCue.Core.Config;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;
using AgentCue.Routers;

namespace AgentCue.App.Tests;

public class EmitCommandHandlerTests
{
    private static readonly string[] CursorArgs =
    [
        "--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor"
    ];

    [Fact]
    public void CursorStdin_ProducesWorkspaceAndContextKey()
    {
        const string stdin = """
            {
              "workspace_roots": ["E:\\work\\026-AgentCue"],
              "conversation_id": "conv-42",
              "last-assistant-message": "重构完成，测试全绿"
            }
            """;

        var payload = EmitCommandHandler.BuildPayload(CursorArgs, stdin);

        Assert.NotNull(payload);
        Assert.Equal("cursor", payload!["SourceId"]!.GetValue<string>());
        Assert.Equal("workspace", payload["RouteType"]!.GetValue<string>());
        Assert.Equal("E:\\work\\026-AgentCue", payload["ContextKey"]!.GetValue<string>());
        Assert.Equal("重构完成，测试全绿", payload["Title"]!.GetValue<string>());
        Assert.Equal("conv-42", payload["Subtitle"]!.GetValue<string>());
        var route = payload["RoutePayload"]!;
        Assert.Equal("E:\\work\\026-AgentCue", route["workspacePath"]!.GetValue<string>());
        Assert.Equal("Cursor", route["windowHint"]!.GetValue<string>());
    }

    [Fact]
    public void DifferentWorkspaces_ProduceIndependentContextKeys()
    {
        var first = EmitCommandHandler.BuildPayload(
            CursorArgs,
            """{ "workspace_roots": ["E:\\work\\026-AgentCue"], "conversation_id": "c1" }""");
        var second = EmitCommandHandler.BuildPayload(
            CursorArgs,
            """{ "workspace_roots": ["E:\\work\\024-KnowledgeBase"], "conversation_id": "c2" }""");

        Assert.NotEqual(
            first!["ContextKey"]!.GetValue<string>(),
            second!["ContextKey"]!.GetValue<string>());
        Assert.Equal("E:\\work\\024-KnowledgeBase", second["ContextKey"]!.GetValue<string>());
    }

    [Fact]
    public void ClaudeCli_UsesCwdAndSessionId()
    {
        string[] args = ["--emit", "--source", "claude", "--route", "app-window", "--window-hint", "WindowsTerminal"];
        var payload = EmitCommandHandler.BuildPayload(
            args,
            """{ "cwd": "E:\\work\\demo", "session_id": "sess-9", "last_assistant_message": "已完成" }""");

        Assert.NotNull(payload);
        Assert.Equal("claude", payload!["SourceId"]!.GetValue<string>());
        Assert.Equal("app-window", payload["RouteType"]!.GetValue<string>());
        Assert.Equal("E:\\work\\demo", payload["ContextKey"]!.GetValue<string>());
        Assert.Equal("sess-9", payload["Subtitle"]!.GetValue<string>());
        Assert.Equal("WindowsTerminal", payload["RoutePayload"]!["appHint"]!.GetValue<string>());
    }

    [Fact]
    public void ExplicitArguments_OverrideStdin()
    {
        string[] args =
        [
            "--emit", "--source", "codex", "--route", "app-window",
            "--title", "编译完成", "--workspace", "E:\\work\\explicit"
        ];
        var payload = EmitCommandHandler.BuildPayload(args, """{ "cwd": "E:\\work\\stdin" }""");

        Assert.Equal("编译完成", payload!["Title"]!.GetValue<string>());
        Assert.Equal("E:\\work\\explicit", payload["ContextKey"]!.GetValue<string>());
    }

    [Fact]
    public void MissingStdin_StillBuildsUsablePayload()
    {
        var payload = EmitCommandHandler.BuildPayload(["--emit", "--source", "cursor"], null);

        Assert.NotNull(payload);
        Assert.Equal("cursor", payload!["SourceId"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(payload["Title"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(payload["ContextKey"]!.GetValue<string>()));
    }

    [Fact]
    public void EmitFlag_IsDetectedCaseInsensitively()
    {
        Assert.True(EmitCommandHandler.IsEmitInvocation(["--EMIT"]));
        Assert.False(EmitCommandHandler.IsEmitInvocation(["--source", "cursor"]));
    }

    [Fact]
    public void EmitAndMainProcess_ResolveTheSameRulesPath()
    {
        // --emit 与主进程必须由同一个 AppPaths 决定配置路径，
        // 否则会出现"主进程读 LocalAppData、子命令读安装目录"的 401 错位。
        var paths = AppPaths.Current;

        Assert.Equal(paths.RulesFilePath, ConfigLoader.ResolveDefaultPath());
        Assert.Equal(paths.QueueSnapshotPath, new JsonFileQueueStore().FilePath);
        Assert.EndsWith(
            Path.Combine("AgentCue", "config", "rules.json"),
            paths.RulesFilePath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmitReadsPortAndTokenFromSharedRulesFile()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-emit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            Directory.CreateDirectory(paths.ConfigDirectory);
            // 仅写必要键，其余走默认值；端口刻意避开默认 18923。
            File.WriteAllText(
                paths.RulesFilePath,
                """{ "HttpPort": 19777, "AuthToken": "shared-token-0123456789abcdef" }""");

            var handler = new CapturingHandler();
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(1500) };

            var exitCode = await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "cursor", "--route", "workspace"],
                """{ "workspace_roots": ["E:\\work\\demo"] }""",
                http,
                paths);

            Assert.Equal(0, exitCode);
            Assert.NotNull(handler.LastRequest);
            Assert.Equal("127.0.0.1", handler.LastRequest!.RequestUri!.Host);
            Assert.Equal(19777, handler.LastRequest.RequestUri.Port);
            Assert.Equal(
                "shared-token-0123456789abcdef",
                handler.LastRequest.Headers.TryGetValues("X-AgentCue-Token", out var values)
                    ? values.Single()
                    : null);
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
    public async Task EmitWithoutRulesFile_StaysSilentAndPostsNothing()    {
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-emit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            var handler = new CapturingHandler();
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(1500) };

            var exitCode = await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "cursor"],
                null,
                http,
                paths);

            // 无配置即静默返回，绝不外抛、绝不阻塞编辑器。
            Assert.Equal(0, exitCode);
            Assert.Null(handler.LastRequest);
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
    public void TerminalRoute_KeepsTerminalRoute_WhenNoVisibleAncestor()
    {
        // 父进程链上没有可见主窗口：保留 terminal 路由和工作区路径，不降级成 app-window。
        var empty = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, null, null, @"E:\work\ProjectB", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal"],
            null,
            empty,
            IntPtr.Zero);

        Assert.Equal("terminal", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal(@"E:\work\ProjectB", payload["RoutePayload"]!["workspacePath"]!.GetValue<string>());
        Assert.Null(payload["RoutePayload"]!["hwnd"]);
        Assert.Null(payload["RoutePayload"]!["appHint"]);
        Assert.Null(payload["RoutePayload"]!["terminalHwnd"]);
    }

    [Fact]
    public void TerminalRoute_UpgradesToHwnd_WhenAncestorWindowCaptured()
    {
        var empty = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, null, null, @"E:\work\ProjectB", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--workspace", @"E:\work\ProjectB"],
            null,
            empty,
            new IntPtr(88001));

        Assert.Equal("hwnd", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal("88001", payload["RoutePayload"]!["hwnd"]!.GetValue<string>());
        Assert.Equal(@"E:\work\ProjectB", payload["RoutePayload"]!["workspacePath"]!.GetValue<string>());
        Assert.Equal("claude", payload["SourceId"]!.GetValue<string>());
    }

    [Fact]
    public void ConversationTitle_UsesPromptPrefix_AndKeepsHostHwndOnAnyRoute()
    {
        const string prompt = "帮我把登录页的错误提示改成中文并且补上单元测试覆盖边界情况并核对截图";
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor"],
            "{\"prompt\":\"" + prompt + "\",\"conversation_title\":\"任务执行中\"}",
            null,
            new IntPtr(4242));

        Assert.NotNull(payload);
        Assert.Equal("workspace", payload!["RouteType"]!.GetValue<string>());
        var route = payload["RoutePayload"]!;
        Assert.Equal("4242", route["hostHwnd"]!.GetValue<string>());
        var fingerprint = route["conversationTitle"]!.GetValue<string>();
        Assert.Equal(EmitCommandHandler.BuildConversationTitle(prompt, "任务执行中"), fingerprint);
        Assert.True(fingerprint.Length < prompt.Length);
        Assert.StartsWith("帮我把登录页", fingerprint);
    }

    [Fact]
    public void WorkspaceRoots_AndToolName_FillTitleAndActionSubtitle()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor", "--kind", "running"],
            """
            {
              "hook_event_name": "PreToolUse",
              "tool_name": "Read",
              "workspace_roots": ["E:\\work\\026-AgentCue", "E:\\work\\other"]
            }
            """);

        Assert.NotNull(payload);
        Assert.Equal("026-AgentCue", payload!["Title"]!.GetValue<string>());
        Assert.Equal(@"E:\work\026-AgentCue", payload["RoutePayload"]!["workspacePath"]!.GetValue<string>());
        var subtitle = payload["Subtitle"]!.GetValue<string>();
        Assert.Contains("Read", subtitle);
        Assert.True(subtitle.Contains("工具调用", StringComparison.Ordinal)
            || subtitle.Contains("Tool:", StringComparison.Ordinal));
        Assert.Equal(subtitle, payload["RoutePayload"]!["toolAction"]!.GetValue<string>());
    }

    [Fact]
    public void ProjectPath_IsAcceptedWhenOtherWorkspaceFieldsAreAbsent()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--kind", "running"],
            """{ "projectPath": "E:\\work\\FromProject", "query": "把按钮对齐" }""");

        Assert.Equal(@"E:\work\FromProject", payload!["RoutePayload"]!["workspacePath"]!.GetValue<string>());
        Assert.Equal("把按钮对齐", payload["Title"]!.GetValue<string>());
    }

    [Fact]
    public void HostWindowTitle_StripsEditorSuffix_AndBecomesRealTitle()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor", "--kind", "running"],
            """{ "conversation_id": "sess-window" }""",
            null,
            new IntPtr(88001),
            _ => "026-AgentCue - Cursor");

        Assert.NotNull(payload);
        Assert.Equal("026-AgentCue", payload!["Title"]!.GetValue<string>());
        Assert.Equal("026-AgentCue", payload["RoutePayload"]!["conversationTitle"]!.GetValue<string>());
        Assert.Equal("88001", payload["RoutePayload"]!["hostHwnd"]!.GetValue<string>());
        Assert.False(payload["RoutePayload"]!.AsObject().ContainsKey("titleFallback"));
    }

    [Fact]
    public void RunningWithoutAnyName_UsesHostContextSubtitle()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal", "--window-hint", "WindowsTerminal", "--kind", "running"],
            null);

        var subtitle = payload!["Subtitle"]!.GetValue<string>();
        Assert.Contains("WindowsTerminal", subtitle);
        Assert.True(subtitle.Contains("后台会话", StringComparison.Ordinal)
            || subtitle.Contains("Background session", StringComparison.Ordinal));
        Assert.DoesNotContain("任务正在后台执行", subtitle);
    }

    [Fact]
    public void ConversationTitle_SkipsGenericLabels()
    {
        Assert.Equal("会话甲", EmitCommandHandler.BuildConversationTitle("任务执行中", "会话甲"));
        Assert.Null(EmitCommandHandler.BuildConversationTitle("任务已完成", "Task completed"));
        Assert.Null(EmitCommandHandler.BuildConversationTitle(null, "等待决定"));
    }

    [Fact]
    public void ExplicitHwnd_BecomesHwndRoute_WithoutRequiringAncestorWalk()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "codex", "--route", "terminal", "--hwnd", "0x2A"],
            null,
            null);

        Assert.Equal("hwnd", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal("42", payload["RoutePayload"]!["hwnd"]!.GetValue<string>());
    }

    [Fact]
    public void TerminalRoute_KeepsTerminalRoute_WhenOnlyPidCaptured()
    {
        // 多开终端：拿不到精确句柄，但有 PID —— 路由层可以做标题打分，必须保留 terminal。
        var pidOnly = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, 9001, "WindowsTerminal", @"E:\work\ProjectB", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal"],
            null,
            pidOnly);

        Assert.Equal("terminal", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal("9001", payload["RoutePayload"]!["terminalPid"]!.GetValue<string>());
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    [Fact]
    public void TerminalRoute_IncludesCapturedContext()
    {
        var terminal = new TerminalContextDetector.TerminalContext(
            ConsoleHwnd: IntPtr.Zero,
            TerminalHwnd: new IntPtr(4242),
            TerminalPid: 9001,
            TerminalProcess: "WindowsTerminal",
            WorkspacePath: @"E:\work\ProjectB",
            AncestorChain: []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal"],
            null,
            terminal);

        Assert.NotNull(payload);
        Assert.Equal("terminal", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal("opencode", payload["SourceId"]!.GetValue<string>());

        var route = payload["RoutePayload"]!;
        Assert.Equal("4242", route["terminalHwnd"]!.GetValue<string>());
        Assert.Equal("9001", route["terminalPid"]!.GetValue<string>());
        Assert.Equal("WindowsTerminal", route["terminalProcess"]!.GetValue<string>());
        // stdin 未提供 cwd / workspace_roots 时，回落到捕获到的当前目录。
        Assert.Equal(@"E:\work\ProjectB", route["workspacePath"]!.GetValue<string>());
        Assert.Equal("opencode", route["sourceId"]!.GetValue<string>());
    }

    [Fact]
    public void TerminalRoute_OmitsMissingContextFields()
    {
        var terminal = new TerminalContextDetector.TerminalContext(
            ConsoleHwnd: IntPtr.Zero,
            TerminalHwnd: IntPtr.Zero,
            TerminalPid: null,
            TerminalProcess: null,
            WorkspacePath: null,
            AncestorChain: []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal"],
            null,
            terminal);

        var route = payload!["RoutePayload"]!;
        // 探测不到就什么都不写，避免污染路由层判定。
        Assert.Null(route["terminalHwnd"]);
        Assert.Null(route["terminalPid"]);
        Assert.Null(route["terminalProcess"]);
    }

    [Fact]
    public void ExplicitWorkspace_BeatsCapturedCurrentDirectory()
    {
        var terminal = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, null, null, @"C:\fallback\dir", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal", "--workspace", @"E:\work\Explicit"],
            null,
            terminal);

        Assert.Equal(@"E:\work\Explicit", payload!["RoutePayload"]!["workspacePath"]!.GetValue<string>());
    }

    [Fact]
    public void StdinWorkspaceRoots_BeatCapturedCurrentDirectory()
    {
        var terminal = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, IntPtr.Zero, null, null, @"C:\fallback\dir", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "terminal"],
            """{ "workspace_roots": ["E:\\work\\FromStdin"] }""",
            terminal);

        Assert.Equal(@"E:\work\FromStdin", payload!["RoutePayload"]!["workspacePath"]!.GetValue<string>());
    }

    [Fact]
    public void AppWindowRoute_DoesNotIncludeTerminalKeys()
    {
        var terminal = new TerminalContextDetector.TerminalContext(
            IntPtr.Zero, new IntPtr(4242), 9001, "WindowsTerminal", @"E:\work\ProjectB", []);

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "opencode", "--route", "app-window"],
            null,
            terminal);

        var route = payload!["RoutePayload"]!;
        Assert.Null(route["terminalHwnd"]);
        Assert.Null(route["terminalPid"]);
        Assert.Equal("opencode", route["appHint"]!.GetValue<string>());
    }

    [Fact]
    public async Task NonTerminalRoute_SkipsTerminalDetection()
    {
        var detected = 0;
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-emit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            Directory.CreateDirectory(paths.ConfigDirectory);
            File.WriteAllText(paths.RulesFilePath, """{ "HttpPort": 19779, "AuthToken": "tok" }""");

            using var http = new HttpClient(new CapturingHandler());
            await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "cursor", "--route", "app-window"],
                null,
                http,
                paths,
                () =>
                {
                    detected++;
                    return new TerminalContextDetector.TerminalContext(
                        IntPtr.Zero, IntPtr.Zero, null, null, null, []);
                });

            // app-window 用不到终端线索，探测一次都不该发生（否则白白拖慢 --emit）。
            Assert.Equal(0, detected);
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
    public async Task TerminalRoute_InvokesTerminalDetection()
    {
        var detected = 0;
        var sandbox = Path.Combine(Path.GetTempPath(), "agentcue-emit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            Directory.CreateDirectory(paths.ConfigDirectory);
            File.WriteAllText(paths.RulesFilePath, """{ "HttpPort": 19780, "AuthToken": "tok" }""");

            using var http = new HttpClient(new CapturingHandler());
            await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "opencode", "--route", "terminal"],
                null,
                http,
                paths,
                () =>
                {
                    detected++;
                    return new TerminalContextDetector.TerminalContext(
                        IntPtr.Zero, new IntPtr(1234), 5678, "WindowsTerminal", @"E:\work\ProjectB", []);
                });

            Assert.Equal(1, detected);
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
    public void ReadUtf8_DecodesChinesePromptWithoutUsingAnsiCodePage()
    {
        var json = """{"prompt":"提交git代码","conversation_id":"94caa725-9117-4bed-a393-b06e2393900d"}""";
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
        using var stream = new MemoryStream(bytes);

        var text = EmitCommandHandler.ReadUtf8(stream);
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace"],
            text);

        Assert.Contains("提交git代码", text, StringComparison.Ordinal);
        Assert.DoesNotContain("杩", text, StringComparison.Ordinal);
        Assert.Equal("提交git代码", payload!["Title"]!.GetValue<string>());
    }

    [Fact]
    public void HiddenConfigDirectory_RunningWithoutPrompt_IsDropped()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running", "--workspace", @"C:\Users\demo\.claude"],
            null);

        Assert.Null(payload);
    }

    [Fact]
    public void CursorRunningWithoutPromptWorkspaceOrSession_IsIgnored()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--kind", "running"],
            """{ "prompt": "", "workspace_roots": [], "conversation_id": "" }""");

        Assert.Null(payload);
    }

    [Fact]
    public void CursorRunning_WithAnyIdentity_IsKept()
    {
        var withPrompt = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--kind", "running"],
            """{ "prompt": "rename the badge" }""");
        var withWorkspace = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--kind", "running", "--workspace", "sample-repo"],
            null);
        var withSession = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--kind", "running"],
            """{ "conversation_id": "sess-1" }""");

        Assert.NotNull(withPrompt);
        Assert.NotNull(withWorkspace);
        Assert.Null(withSession);
    }

    [Fact]
    public void ClaudeRunning_SessionIdAlone_IsDropped()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running"],
            """{ "session_id": "internal-session" }""");

        Assert.Null(payload);
    }

    [Fact]
    public void ClaudeRunning_WithWorkspacePromptOrTool_IsKept()
    {
        var withWorkspace = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            null);
        var withPrompt = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running"],
            """{ "prompt": "ship the patch" }""");
        var withTool = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running"],
            """{ "tool_name": "Read", "session_id": "internal-1" }""");

        Assert.NotNull(withWorkspace);
        Assert.NotNull(withPrompt);
        Assert.NotNull(withTool);
        Assert.Equal(AgentTaskKind.Running, withPrompt!["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void ClaudeCrossRead_CursorAncestorOrCursorFields_IsDropped()
    {
        var fromCursor = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            """{ "prompt": "edit the readme" }""",
            terminal: null,
            ancestorProcessNames: ["AgentCue.App.exe", "Cursor.exe"]);
        var withField = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            """{ "prompt": "edit the readme", "cursor_version": "2.1.0", "composer_id": "abc" }""",
            terminal: null,
            ancestorProcessNames: ["claude.exe", "Cursor.exe"]);

        Assert.Null(fromCursor);
        Assert.Null(withField);
    }

    [Fact]
    public void ClaudeInsideCursorTerminal_WithRealClaudeProcess_IsKept()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            """{ "prompt": "edit the readme" }""",
            terminal: null,
            ancestorProcessNames: ["claude.exe", "WindowsTerminal.exe", "Cursor.exe"]);

        Assert.NotNull(payload);
        Assert.Equal("claude", payload!["SourceId"]!.GetValue<string>());
        Assert.Equal(AgentTaskKind.Running, payload["Kind"]!.GetValue<string>());
    }

    [Fact]
    public void ClaudeRunningWithoutIdentity_IsDropped()
    {
        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running"],
            null);

        Assert.Null(payload);
    }

    [Fact]
    public async Task CursorSilentRunning_DoesNotPost()
    {
        var sandbox = Path.Combine(AppContext.BaseDirectory, "agentcue-emit-silent-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AppPaths.AtRoot(sandbox);
            Directory.CreateDirectory(paths.ConfigDirectory);
            File.WriteAllText(paths.RulesFilePath, """{ "HttpPort": 19771, "AuthToken": "silent-token" }""");
            var handler = new CapturingHandler();
            using var http = new HttpClient(handler);

            var exitCode = await EmitCommandHandler.RunAsync(
                ["--emit", "--source", "cursor", "--kind", "running"],
                """{ "prompt": " ", "workspace_roots": [] }""",
                http,
                paths,
                listWindows: () => []);

            Assert.Equal(0, exitCode);
            Assert.Null(handler.LastRequest);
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
    public void WorkspaceRoute_FillsHostHwndFromVisibleWindowWhenAncestorMisses()
    {
        var windows = new[]
        {
            new DesktopWindow(new IntPtr(11), "other - Antigravity", "Antigravity"),
            new DesktopWindow(new IntPtr(77), "011-video-editing-workflow - Antigravity", "Antigravity")
        };

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "antigravity", "--route", "workspace", "--kind", "completed"],
            """{ "workspace_roots": ["E:\\work\\011-video-editing-workflow"] }""",
            terminal: null,
            ancestorHwnd: IntPtr.Zero,
            listWindows: () => windows,
            foregroundHwnd: 11);

        Assert.NotNull(payload);
        Assert.Equal("workspace", payload!["RouteType"]!.GetValue<string>());
        Assert.Equal("77", payload["RoutePayload"]![AgentTaskEvent.HostHwndKey]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolHeartbeats_SameConversation_StayOneRunningCard()
    {
        var engine = new TaskQueueEngine(new MemoryQueue(), TimeSpan.FromSeconds(3));
        var prompt = EmitCommandHandler.BuildPayload(
            CursorRunningArgs,
            """
            {
              "prompt": "把登录页的错误提示改成中文",
              "conversation_id": "conv-9",
              "generation_id": "gen-0",
              "workspace_roots": ["E:\\work\\026-AgentCue"]
            }
            """);
        var list = ToolPayload("List", "gen-1");
        var write = ToolPayload("Write", "gen-2");
        var grep = ToolPayload("Grep", "gen-3");

        Assert.NotNull(prompt);
        Assert.Equal(@"E:\work\026-AgentCue", prompt!["ContextKey"]!.GetValue<string>());
        foreach (var payload in new[] { prompt, list, write, grep })
        {
            var key = payload!["ContextKey"]!.GetValue<string>();
            Assert.Equal(@"E:\work\026-AgentCue", key);
            Assert.DoesNotContain("gen-", key, StringComparison.Ordinal);
            Assert.DoesNotContain("List", key, StringComparison.Ordinal);
            Assert.DoesNotContain("Write", key, StringComparison.Ordinal);
            Assert.DoesNotContain("Grep", key, StringComparison.Ordinal);
            Assert.DoesNotContain("工具调用", key, StringComparison.Ordinal);
        }

        var t0 = new DateTimeOffset(2026, 12, 16, 10, 6, 0, TimeSpan.Zero);
        await engine.EnqueueEventAsync(ToEvent(prompt, "prompt", t0));
        await engine.EnqueueEventAsync(ToEvent(list!, "list", t0.AddSeconds(1)));
        var afterList = Assert.Single(engine.GetSnapshot());
        Assert.Equal("prompt", afterList.EventId);
        Assert.Equal("把登录页的错误提示改成中文", afterList.Title);
        Assert.Contains("List", afterList.Subtitle, StringComparison.Ordinal);

        await engine.EnqueueEventAsync(ToEvent(write!, "write", t0.AddSeconds(2)));
        var afterWrite = Assert.Single(engine.GetSnapshot());
        Assert.Equal("prompt", afterWrite.EventId);
        Assert.Equal("把登录页的错误提示改成中文", afterWrite.Title);
        Assert.Contains("Write", afterWrite.Subtitle, StringComparison.Ordinal);

        await engine.EnqueueEventAsync(ToEvent(grep!, "grep", t0.AddSeconds(3)));
        var afterGrep = Assert.Single(engine.GetSnapshot());
        Assert.Equal("prompt", afterGrep.EventId);
        Assert.Equal("把登录页的错误提示改成中文", afterGrep.Title);
        Assert.Contains("Grep", afterGrep.Subtitle, StringComparison.Ordinal);

        var done = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor", "--kind", "completed"],
            """
            {
              "conversation_id": "conv-9",
              "generation_id": "gen-9",
              "workspace_roots": ["E:\\work\\026-AgentCue"],
              "last-assistant-message": "改完了"
            }
            """);
        await engine.EnqueueEventAsync(ToEvent(done!, "done", t0.AddSeconds(4)));

        var only = Assert.Single(engine.GetSnapshot());
        Assert.Equal(AgentTaskKind.Completed, only.Kind);
        Assert.False(only.IsRunning);
        Assert.DoesNotContain(engine.GetSnapshot(), item => item.IsRunning);
    }

    [Fact]
    public void SessionId_PrefersConversationOverGeneration_AndComposerOverGeneration()
    {
        var withConversation = EmitCommandHandler.BuildPayload(
            CursorRunningArgs,
            """
            {
              "conversation_id": "conv-9",
              "composer_id": "comp-1",
              "generation_id": "gen-4",
              "hook_event_name": "PostToolUse",
              "tool_name": "Shell"
            }
            """);
        var withComposer = EmitCommandHandler.BuildPayload(
            CursorRunningArgs,
            """
            {
              "composer_id": "comp-1",
              "generation_id": "gen-8",
              "hook_event_name": "PostToolUse",
              "tool_name": "Write"
            }
            """);

        Assert.Equal("conv-9", withConversation!["ContextKey"]!.GetValue<string>());
        Assert.Equal("comp-1", withComposer!["ContextKey"]!.GetValue<string>());
        Assert.DoesNotContain("Shell", withConversation["ContextKey"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("Write", withComposer["ContextKey"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    private static readonly string[] CursorRunningArgs =
    [
        "--emit", "--source", "cursor", "--route", "workspace", "--window-hint", "Cursor", "--kind", "running"
    ];

    private static JsonObject? ToolPayload(string tool, string generation)
    {
        return EmitCommandHandler.BuildPayload(
            CursorRunningArgs,
            $$"""
            {
              "hook_event_name": "PreToolUse",
              "tool_name": "{{tool}}",
              "conversation_id": "conv-9",
              "generation_id": "{{generation}}",
              "workspace_roots": ["E:\\work\\026-AgentCue"]
            }
            """);
    }

    private static AgentTaskEvent ToEvent(JsonObject payload, string id, DateTimeOffset timestamp)
    {
        var route = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload["RoutePayload"] is JsonObject routeNode)
        {
            foreach (var pair in routeNode)
            {
                if (pair.Value is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    route[pair.Key] = text;
                }
            }
        }

        var state = payload["State"]!.GetValue<string>().Equals("Running", StringComparison.OrdinalIgnoreCase)
            ? AgentTaskState.Running
            : AgentTaskState.Completed;
        return new AgentTaskEvent(
            id,
            payload["SourceId"]!.GetValue<string>(),
            payload["ContextKey"]!.GetValue<string>(),
            payload["Title"]!.GetValue<string>(),
            payload["Subtitle"]?.GetValue<string>(),
            state,
            timestamp,
            payload["RouteType"]!.GetValue<string>(),
            route,
            payload["Kind"]!.GetValue<string>());
    }

    private sealed class MemoryQueue : IQueueStore
    {
        private IReadOnlyList<AgentTaskEvent> _items = [];

        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct)
        {
            return Task.FromResult(_items);
        }

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct)
        {
            _items = items.ToArray();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void TryReadMainWindow_RefreshesLiveProcess_AndReturnsZeroForMissingPid()
    {
        EmitCommandHandler.TryReadMainWindow(Environment.ProcessId);
        Assert.Equal(IntPtr.Zero, EmitCommandHandler.TryReadMainWindow(-1));
    }

    [Fact]
    public void ClaudeRunning_GenericPowerShellWindowTitle_IsDropped()
    {
        // 复现实机故障：无 prompt / workspace / tool_name，仅抓到短命 Windows PowerShell 窗口。
        var windows = new[]
        {
            new DesktopWindow(new IntPtr(9001), "Windows PowerShell", "powershell", 1234)
        };

        var payload = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running"],
            null,
            terminal: null,
            ancestorHwnd: new IntPtr(9001),
            readWindowTitle: _ => "Windows PowerShell",
            listWindows: () => windows,
            ancestorProcessNames: ["AgentCue.App.exe", "powershell.exe"]);

        Assert.Null(payload);
    }

    [Fact]
    public void ClaudeCrossRead_CursorEnvironment_WhenAncestorChainBroken_IsDropped()
    {
        var dropped = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            """{ "prompt": "edit file" }""",
            terminal: null,
            ancestorProcessNames: ["AgentCue.App.exe", "powershell.exe"],
            readEnvironmentVariable: key => key == "CURSOR_TRACE_ID" ? "trace-1" : null);

        var keptRealClaude = EmitCommandHandler.BuildPayload(
            ["--emit", "--source", "claude", "--route", "terminal", "--kind", "running", "--workspace", @"E:\work\026-AgentCue"],
            """{ "prompt": "edit file" }""",
            terminal: null,
            ancestorProcessNames: ["AgentCue.App.exe", "claude.exe", "powershell.exe"],
            readEnvironmentVariable: key => key == "CURSOR_TRACE_ID" ? "trace-1" : null);

        Assert.Null(dropped);
        Assert.NotNull(keptRealClaude);
    }
}