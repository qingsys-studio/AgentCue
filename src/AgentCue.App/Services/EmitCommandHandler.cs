using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCue.Core.Config;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// <c>--emit</c> 无窗体子命令：把一次任务完成事实直接投递到本地 HTTP 采集器。
/// 全程静默，异常不外抛，绝不阻塞外部编辑器或终端。
/// <para>
/// 配置一律经 <see cref="AppPaths"/> 解析，与主进程共用同一份
/// <c>rules.json</c>，否则端口或令牌错位会直接表现为 401。
/// </para>
/// </summary>
public static class EmitCommandHandler
{
    public const string EmitFlag = "--emit";

    public static bool IsEmitInvocation(IReadOnlyList<string> args)
    {
        return args.Any(arg => arg.Equals(EmitFlag, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        string? inputJson = null,
        HttpClient? http = null,
        AppPaths? paths = null,
        Func<TerminalContextDetector.TerminalContext>? detectTerminal = null,
        Func<IntPtr?>? captureAncestorHwnd = null,
        Func<IReadOnlyList<string>>? readAncestorProcessNames = null,
        Func<IReadOnlyList<DesktopWindow>>? listWindows = null,
        Func<long, string?>? readWindowTitle = null)
    {
        try
        {
            var ancestors = readAncestorProcessNames is null
                ? CaptureAncestorProcessNames()
                : readAncestorProcessNames();
            var payload = BuildPayload(
                args,
                inputJson,
                ResolveTerminalContext(args, detectTerminal),
                ResolveAncestorHwnd(args, captureAncestorHwnd),
                readWindowTitle,
                listWindows ?? WorkspaceWindowActivator.ListVisibleWindows,
                HwndWindowActivator.TryGetForegroundWindow().ToInt64(),
                ancestors,
                Environment.GetEnvironmentVariable);
            if (payload is null)
            {
                return 0;
            }

            // 与主进程同源：默认取 AppPaths.Current，主进程与子命令必然读到同一份 rules.json。
            var appPaths = paths ?? AppPaths.Current;
            var rules = LoadRules(appPaths.RulesFilePath);
            if (rules.HttpPort <= 0 || string.IsNullOrWhiteSpace(rules.AuthToken))
            {
                return 0;
            }

            var client = http ?? new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
            var ownsClient = http is null;
            try
            {
                var uri = new Uri(
                    "http://127.0.0.1:" + rules.HttpPort.ToString(CultureInfo.InvariantCulture) + "/api/events");
                var body = new StringContent(payload.ToJsonString(), Encoding.UTF8);
                body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
                {
                    CharSet = "utf-8"
                };
                using var request = new HttpRequestMessage(HttpMethod.Post, uri)
                {
                    Content = body
                };
                request.Headers.TryAddWithoutValidation("X-AgentCue-Token", rules.AuthToken);
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                if (ownsClient)
                {
                    client.Dispose();
                }
            }
        }
        catch (Exception)
        {
            // 静默容错：绝不阻塞外部编辑器或终端。
        }

        return 0;
    }

    /// <summary>
    /// 按 UTF-8 读取标准输入。钩子 JSON 是 UTF-8，不能用控制台默认代码页（中文 Windows 上是 GBK）。
    /// </summary>
    public static string ReadUtf8(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var reader = new StreamReader(
            input,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        return reader.ReadToEnd();
    }

    public static JsonObject? BuildPayload(IReadOnlyList<string> args, string? inputJson)
    {
        return BuildPayload(args, inputJson, null);
    }

    /// <summary>
    /// 构造投递体。<paramref name="terminal"/> 为 <c>--emit</c> 现场捕获的终端上下文，
    /// 仅在 <c>--route terminal</c> 时写入 <c>RoutePayload</c>。
    /// </summary>
    public static JsonObject? BuildPayload(
        IReadOnlyList<string> args,
        string? inputJson,
        TerminalContextDetector.TerminalContext? terminal,
        IntPtr? ancestorHwnd = null,
        Func<long, string?>? readWindowTitle = null,
        Func<IReadOnlyList<DesktopWindow>>? listWindows = null,
        long foregroundHwnd = 0,
        IReadOnlyList<string>? ancestorProcessNames = null,
        Func<string, string?>? readEnvironmentVariable = null)
    {
        var options = ParseArgs(args);
        var stdin = ParseJson(inputJson);

        var source = FirstNonEmpty(options.GetValueOrDefault("source"), "emit");
        var route = FirstNonEmpty(options.GetValueOrDefault("route"), "app-window");

        // 显式 --hwnd 优先。否则在 terminal 路由且调用方传入了可见祖先窗口时，
        // 把路由升级为 hwnd（精度 4），点击时直接激活那个宿主窗口。
        // ancestorHwnd 为 Zero 表示已经回溯过但没找到，保留 terminal 与工作区路径。
        var hwndRoute = TryReadExplicitHwnd(options);
        if (hwndRoute is null
            && route.Equals("terminal", StringComparison.OrdinalIgnoreCase)
            && ancestorHwnd is IntPtr ancestor
            && ancestor != IntPtr.Zero)
        {
            hwndRoute = ancestor.ToInt64();
        }

        if (hwndRoute is > 0)
        {
            route = "hwnd";
        }

        var windowHint = FirstNonEmpty(options.GetValueOrDefault("window-hint"), SourceHint(source));
        var workspace = FirstNonEmpty(
            options.GetValueOrDefault("workspace"),
            ExtractWorkspace(stdin),
            terminal?.WorkspacePath);
        var kind = ResolveKind(options);
        var hostHwnd = ResolveHostHwnd(hwndRoute, ancestorHwnd, terminal);
        if (hostHwnd is not > 0 && listWindows is not null)
        {
            hostHwnd = TryLookupHostHwnd(listWindows, source, workspace, foregroundHwnd);
        }
        var titleFromWindow = false;
        var title = FirstNonEmpty(options.GetValueOrDefault("title"), ExtractTitle(stdin, workspace));
        if (string.IsNullOrWhiteSpace(title) && hostHwnd is > 0)
        {
            // 缺 workspace 且同源存在多个窗口时，hostHwnd 只是 candidates[0] 这类
            // "随便挑一个"的兜底结果（SelectClientHost 在无 workspaceHint 时直接取第一个）。
            // 此时它的窗口标题属于另一个工程，拿来当任务标题会误导用户
            // （实测把「Grok Build 3.33.38」显示成了 026-AgentCue 的任务名）。
            // 因此只在这条兜底选择"唯一可信"时才采用窗口标题。
            if (IsHostWindowTitleTrustworthy(workspace, listWindows, hostHwnd.Value))
            {
                title = TryHostWindowTitle(hostHwnd.Value, readWindowTitle);
                titleFromWindow = !string.IsNullOrWhiteSpace(title);
            }
        }

        var titleIsFallback = false;
        if (string.IsNullOrWhiteSpace(title))
        {
            // 执行中 / 待确认都不能谎报"任务已完成"，否则卡片文案自相矛盾。
            title = DefaultTitleForKind(kind);
            titleIsFallback = true;
        }

        var session = ExtractSession(stdin);
        var prompt = FirstNonEmpty(options.GetValueOrDefault("title"), ExtractPrompt(stdin));
        if (IsCursorCrossReadClaude(source, stdin, ancestorProcessNames, readEnvironmentVariable))
        {
            // 调试输出即可。不能写 diagnostics.log：单元测试会走到这条分支，
            // 而诊断日志默认落在真实 LocalAppData，测试必须零污染。
            Debug.WriteLine("[AgentCue] 忽略 Cursor 跨读 Claude 配置触发的重复上报");
            return null;
        }

        if (IsContextlessRunning(source, kind, prompt, workspace, ExtractToolName(stdin), titleIsFallback))
        {
            Debug.WriteLine("[AgentCue] 忽略无上下文 running：prompt、workspace、tool 均为空");
            return null;
        }

        var toolSummary = AgentTaskKind.IsRunning(kind) ? BuildToolSummary(stdin) : null;
        var subtitle = FirstNonEmpty(options.GetValueOrDefault("subtitle"), toolSummary, session);
        if (AgentTaskKind.IsRunning(kind) && titleIsFallback && string.IsNullOrWhiteSpace(subtitle))
        {
            var hostName = FirstNonEmpty(windowHint, source);
            if (!string.IsNullOrWhiteSpace(hostName))
            {
                subtitle = LocalizedDefault("Emit.BackgroundSession", hostName);
            }
        }
        // 身份只取工作区路径和稳定会话 ID。工具名、工具动作、副标题每一步都变，不能写进 ContextKey。
        var contextKey = FirstNonEmpty(
            options.GetValueOrDefault("context-key"),
            workspace,
            session,
            source);

        var payload = new JsonObject
        {
            ["SourceId"] = source,
            ["ContextKey"] = contextKey,
            ["Title"] = title,
            ["Subtitle"] = subtitle,
            ["State"] = AgentTaskKind.IsRunning(kind) ? "Running" : "Completed",
            ["Kind"] = kind,
            ["RouteType"] = route,
            ["Timestamp"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["RoutePayload"] = new JsonObject
            {
                ["workspacePath"] = workspace,
                ["windowHint"] = windowHint,
                ["sourceId"] = source
            }
        };

        if (titleIsFallback)
        {
            payload["RoutePayload"]![AgentTaskEvent.TitleFallbackKey] = kind;
        }

        if (route.Equals("hwnd", StringComparison.OrdinalIgnoreCase))
        {
            if (hwndRoute is long hwndValue && hwndValue > 0)
            {
                payload["RoutePayload"]!["hwnd"] = hwndValue.ToString(CultureInfo.InvariantCulture);
            }
        }
        else if (route.Equals("app-window", StringComparison.OrdinalIgnoreCase))
        {
            payload["RoutePayload"]!["appHint"] = windowHint;
            payload["RoutePayload"]!["titleHint"] = title;
        }
        else if (route.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            ApplyTerminalContext(payload["RoutePayload"]!.AsObject(), terminal);
        }

        if (hostHwnd is > 0)
        {
            payload["RoutePayload"]![AgentTaskEvent.HostHwndKey] =
                hostHwnd.Value.ToString(CultureInfo.InvariantCulture);
        }

        var spoken = FirstNonEmpty(ExtractUserPrompt(stdin), options.GetValueOrDefault("title"));
        var conversationTitle = BuildConversationTitle(spoken, ExtractUpstreamConversationTitle(stdin));
        if (string.IsNullOrWhiteSpace(conversationTitle) && titleFromWindow)
        {
            conversationTitle = title;
        }

        if (!string.IsNullOrWhiteSpace(conversationTitle))
        {
            payload["RoutePayload"]![AgentTaskEvent.ConversationTitleKey] = conversationTitle;
        }

        if (!string.IsNullOrWhiteSpace(toolSummary))
        {
            payload["RoutePayload"]![AgentTaskEvent.ToolActionKey] = toolSummary;
        }

        return payload;
    }

    /// <summary>剥掉编辑器窗口标题里的应用后缀，得到工程名。</summary>
    internal static string? StripHostSuffix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        string[] suffixes = [" - Cursor", " - Antigravity", " - Visual Studio Code"];
        foreach (var suffix in suffixes)
        {
            if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && text.Length > suffix.Length)
            {
                text = text[..^suffix.Length].Trim();
                break;
            }
        }

        if (text.Length == 0 || IsGenericConversationLabel(text) || IsGenericTerminalWindowTitle(text))
        {
            return null;
        }

        return text;
    }

    /// <summary>
    /// 常见空壳终端窗口标题（例如 Cursor 执行 Shell 工具时临时拉起的 PowerShell 窗口）。
    /// 这类标题不代表真实工程或会话，不能用来冒充任务标题，否则会绕过无上下文 running 拦截。
    /// </summary>
    internal static bool IsGenericTerminalWindowTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim();
        string[] adminPrefixes = ["管理员: ", "管理员:", "Administrator: ", "Administrator:"];
        foreach (var prefix in adminPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..].Trim();
                break;
            }
        }

        if (text.Length == 0)
        {
            return false;
        }

        // 完整路径外壳标题（如 C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe）
        var fileName = Path.GetFileName(text);
        if (!string.IsNullOrWhiteSpace(fileName)
            && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var stem = fileName[..^4];
            if (IsGenericShellName(stem))
            {
                return true;
            }
        }

        return IsGenericShellName(text);
    }

    private static bool IsGenericShellName(string name)
    {
        return name.Equals("Windows PowerShell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PowerShell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PowerShell 7", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Windows Terminal", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Terminal", StringComparison.OrdinalIgnoreCase)
            || name.Equals("命令提示符", StringComparison.Ordinal)
            || name.Equals("Command Prompt", StringComparison.OrdinalIgnoreCase)
            || name.Equals("cmd", StringComparison.OrdinalIgnoreCase)
            || name.Equals("conhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Git Bash", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MINGW64", StringComparison.OrdinalIgnoreCase)
            || name.Equals("bash", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 兜底选出的宿主窗口标题是否可信到可以当任务标题。
    /// <para>
    /// 只有在"这条选择不可能是随便挑的"时才可信：
    /// <list type="bullet">
    ///   <item>有 <c>workspacePath</c>：<c>SelectClientHost</c> 会按工程名过滤窗口，
    ///     命中即说明标题确实属于该工程；</item>
    ///   <item>没有 <c>workspacePath</c>：只有同源候选窗口<b>唯一</b>时才可信。
    ///     多个候选时 <c>SelectClientHost</c> 退化为取第一个（<c>candidates[0]</c>），
    ///     那个窗口可能是另一个工程，其标题绝不能当任务名。</item>
    /// </list>
    /// 无法枚举窗口时保守返回 <c>true</c>：这是原本的行为，不因探测失败而改变输出。
    /// </para>
    /// </summary>
    private static bool IsHostWindowTitleTrustworthy(
        string? workspace,
        Func<IReadOnlyList<DesktopWindow>>? listWindows,
        long hostHwnd)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            return true;
        }

        if (listWindows is null)
        {
            return true;
        }

        try
        {
            var windows = listWindows();
            if (windows is null || windows.Count == 0)
            {
                return true;
            }

            // 统计与 hostHwnd 同进程的窗口数：同源编辑器开了多个窗口时，
            // SelectClientHost 的 candidates[0] 就不具备唯一性。
            var hostProcess = string.Empty;
            foreach (var window in windows)
            {
                if (window.Hwnd.ToInt64() == hostHwnd)
                {
                    hostProcess = window.ProcessName ?? string.Empty;
                    break;
                }
            }

            if (hostProcess.Length == 0)
            {
                return true;
            }

            var sameProcess = 0;
            foreach (var window in windows)
            {
                if (string.Equals(window.ProcessName, hostProcess, StringComparison.OrdinalIgnoreCase))
                {
                    sameProcess++;
                }
            }

            return sameProcess <= 1;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static string? TryHostWindowTitle(long hostHwnd, Func<long, string?>? readWindowTitle)
    {
        if (hostHwnd <= 0)
        {
            return null;
        }

        try
        {
            var raw = readWindowTitle is null
                ? HwndWindowActivator.TryReadWindowTitle(new IntPtr(hostHwnd))
                : readWindowTitle(hostHwnd);
            return StripHostSuffix(raw);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? BuildToolSummary(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        var tool = AsString(root["tool_name"]);
        if (string.IsNullOrWhiteSpace(tool))
        {
            return null;
        }

        var hook = FirstNonEmpty(AsString(root["hook_event_name"]), AsString(root["hookEventName"]));
        if (!string.IsNullOrWhiteSpace(hook)
            && !hook.Equals("PreToolUse", StringComparison.OrdinalIgnoreCase)
            && !hook.Equals("PostToolUse", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(ExtractUserPrompt(root)))
        {
            return null;
        }

        return LocalizedDefault("Emit.ToolSummary", tool.Trim());
    }

    /// <summary>
    /// 可见宿主句柄：显式 hwnd、终端升级得到的句柄，或上下文里已经捕获的顶层窗口。
    /// 最终路由是 workspace / app-window / hwnd 都写同一份，供跨通道合并和窗口激活使用。
    /// </summary>
    private static long? ResolveHostHwnd(
        long? hwndRoute,
        IntPtr? ancestorHwnd,
        TerminalContextDetector.TerminalContext? terminal)
    {
        if (hwndRoute is > 0)
        {
            return hwndRoute;
        }

        if (ancestorHwnd is IntPtr ancestor && ancestor != IntPtr.Zero)
        {
            var value = ancestor.ToInt64();
            if (value > 0)
            {
                return value;
            }
        }

        if (terminal?.TerminalHwnd is IntPtr terminalHwnd && terminalHwnd != IntPtr.Zero)
        {
            var value = terminalHwnd.ToInt64();
            if (value > 0)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// 父进程回溯没有可见窗口时，按来源和工作区目录名在当前顶层窗口里反查主窗口。
    /// 枚举失败不阻断钩子投递。
    /// </summary>
    private static long? TryLookupHostHwnd(
        Func<IReadOnlyList<DesktopWindow>> listWindows,
        string source,
        string? workspace,
        long foregroundHwnd)
    {
        try
        {
            var windows = listWindows();
            if (windows is null || windows.Count == 0)
            {
                return null;
            }

            var foreground = foregroundHwnd > 0 ? new IntPtr(foregroundHwnd) : IntPtr.Zero;
            var hit = WorkspaceWindowActivator.SelectClientHost(windows, source, workspace, foreground);
            if (hit is not { } window || window.Hwnd == IntPtr.Zero)
            {
                return null;
            }

            var value = window.Hwnd.ToInt64();
            return value > 0 ? value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 对话标题指纹：优先用户提示词首行的前 30 个非空字符，否则用上游会话标题。
    /// 通用兜底词（任务执行中 / 任务已完成等）不写入。
    /// </summary>
    internal static string? BuildConversationTitle(string? prompt, string? upstreamTitle)
    {
        return FingerprintLine(prompt) ?? FingerprintLine(upstreamTitle);
    }

    private static string? FingerprintLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var line = FirstContentLine(raw);
        if (line.Length == 0 || IsGenericConversationLabel(line))
        {
            return null;
        }

        var sliced = TakeNonWhitespacePrefix(line, 30);
        return sliced.Length == 0 || IsGenericConversationLabel(sliced) ? null : sliced;
    }

    private static string FirstContentLine(string raw)
    {
        var parts = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    private static string TakeNonWhitespacePrefix(string line, int nonWhitespaceLimit)
    {
        var count = 0;
        var end = 0;
        for (var i = 0; i < line.Length && count < nonWhitespaceLimit; i++)
        {
            if (!char.IsWhiteSpace(line[i]))
            {
                count++;
            }

            end = i + 1;
        }

        return line[..end].TrimEnd();
    }

    private static bool IsGenericConversationLabel(string text)
    {
        return text.Equals("任务执行中", StringComparison.Ordinal)
            || text.Equals("任务已完成", StringComparison.Ordinal)
            || text.Equals("Task Running", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Task completed", StringComparison.OrdinalIgnoreCase)
            || text.Equals("等待确认", StringComparison.Ordinal)
            || text.Equals("等待决定", StringComparison.Ordinal)
            || text.Equals("需要确认", StringComparison.Ordinal)
            || text.Equals("Action Required", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析 <c>--kind</c>：接受 <c>running</c> / <c>completed</c> / <c>action-required</c>，
    /// 缺省、空白或任何非法值一律回落为 <c>completed</c>。
    /// 外部编辑器写错参数时不能让整条提醒失效，因此这里不抛异常也不报错。
    /// </summary>
    public static string ResolveKind(IReadOnlyDictionary<string, string> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return AgentTaskKind.Normalize(options.GetValueOrDefault("kind"));
    }

    /// <summary>
    /// 未传 <c>--title</c> 时的默认标题。
    /// running 走本地化（中文「任务执行中」/ 英文 "Task Running"），且绝不回落到「任务已完成」。
    /// 这里新建一份不落盘的本地化服务，避免 <c>--emit</c> 子进程碰真实配置目录。
    /// </summary>
    private static string DefaultTitleForKind(string kind)
    {
        if (AgentTaskKind.IsRunning(kind))
        {
            return LocalizedDefault("Emit.RunningTitle");
        }

        if (AgentTaskKind.IsActionRequired(kind))
        {
            return LocalizedDefault("State.ActionRequired");
        }

        return LocalizedDefault("Emit.CompletedTitle");
    }

    /// <summary>取一条不落盘的本地化默认标题。中文 / 英文跟随当前 UI 文化。</summary>
    private static string LocalizedDefault(string key, params object?[] args)
    {
        var hint = CultureInfo.CurrentUICulture.Name;
        var localization = new LocalizationService("auto", persist: null, regionHint: () => hint);
        return args.Length == 0 ? localization.Get(key) : localization.Format(key, args);
    }

    /// <summary>把终端上下文写入路由参数。缺失字段一律不写，避免污染路由层判定。</summary>
    private static void ApplyTerminalContext(JsonObject routePayload, TerminalContextDetector.TerminalContext? terminal)
    {
        if (terminal is null)
        {
            return;
        }

        // 精确句柄：仅当确实存在有效且可见的窗口时才写入。
        if (terminal.TerminalHwnd != IntPtr.Zero)
        {
            routePayload["terminalHwnd"] = terminal.TerminalHwnd.ToInt64().ToString(CultureInfo.InvariantCulture);
        }

        if (terminal.TerminalPid is int pid && pid > 0)
        {
            routePayload["terminalPid"] = pid.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(terminal.TerminalProcess))
        {
            routePayload["terminalProcess"] = terminal.TerminalProcess;
        }
    }

    /// <summary>沿父进程链收集进程名，供识别 Cursor 跨读 Claude 配置。失败时返回空列表。</summary>
    internal static IReadOnlyList<string> CaptureAncestorProcessNames(int? startProcessId = null)
    {
        try
        {
            var parents = ReadParentProcessMap();
            var names = new List<string>();
            var current = startProcessId ?? Environment.ProcessId;
            var visited = new HashSet<int>();
            // 向上回溯最多 16 层，避免 Cursor 多层包装子进程导致祖先链提前截断。
            const int maxAncestorNameDepth = 16;
            for (var depth = 0; depth < maxAncestorNameDepth && current > 0; depth++)
            {
                if (!visited.Add(current))
                {
                    break;
                }

                if (!parents.TryGetValue(current, out var link))
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(link.Name))
                {
                    names.Add(link.Name);
                }

                if (link.ParentProcessId == current)
                {
                    break;
                }

                current = link.ParentProcessId;
            }

            return names;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>向上回溯祖先进程的最大层数，防止父进程环死循环。</summary>
    public const int MaxAncestorWindowDepth = 8;

    /// <summary>父进程树上的一个节点。测试用假链注入，生产环境由 Toolhelp 快照填充。</summary>
    public readonly record struct AncestorProcessNode(
        int ProcessId,
        int ParentProcessId,
        string Name,
        IntPtr MainWindowHandle,
        bool WindowVisible);

    /// <summary>
    /// 从 <paramref name="startProcessId"/> 沿父链向上，最多 <see cref="MaxAncestorWindowDepth"/> 层。
    /// 返回第一个主窗口句柄非零且可见的节点；整条链都没有、遇到环或查不到父进程时返回 <c>null</c>。
    /// </summary>
    public static IntPtr? FindVisibleAncestorWindow(int startProcessId, Func<int, AncestorProcessNode?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var visited = new HashSet<int>();
        var current = startProcessId;
        for (var depth = 0; depth < MaxAncestorWindowDepth && current > 0; depth++)
        {
            if (!visited.Add(current))
            {
                return null;
            }

            AncestorProcessNode? node;
            try
            {
                node = lookup(current);
            }
            catch (Exception)
            {
                return null;
            }

            if (node is null)
            {
                return null;
            }

            var snapshot = node.Value;
            if (snapshot.MainWindowHandle != IntPtr.Zero && snapshot.WindowVisible)
            {
                return snapshot.MainWindowHandle;
            }

            if (snapshot.ParentProcessId == current)
            {
                return null;
            }

            current = snapshot.ParentProcessId;
        }

        return null;
    }

    /// <summary>
    /// 用 <c>CreateToolhelp32Snapshot</c> 读取父进程，再取第一个可见 <c>MainWindowHandle</c>。
    /// 跳过 AgentCue 自身与资源管理器，避免把点击焦点拉回灵动岛或桌面。
    /// 任何失败都返回 <c>null</c>，调用方保留原来的 terminal 路由。
    /// </summary>
    internal static IntPtr? CaptureVisibleAncestorWindow(int? startProcessId = null)
    {
        Dictionary<int, ParentLink> parents;
        try
        {
            parents = ReadParentProcessMap();
        }
        catch (Exception)
        {
            return null;
        }

        var start = startProcessId ?? Environment.ProcessId;
        return FindVisibleAncestorWindow(start, pid =>
        {
            if (!parents.TryGetValue(pid, out var link))
            {
                return null;
            }

            var hwnd = TryReadMainWindow(pid);
            var visible = hwnd != IntPtr.Zero
                && SafeIsWindowVisible(hwnd)
                && !IsNeverFocusProcess(link.Name);
            return new AncestorProcessNode(pid, link.ParentProcessId, link.Name, hwnd, visible);
        });
    }

    private readonly record struct ParentLink(int ParentProcessId, string Name);

    private static IntPtr? ResolveAncestorHwnd(IReadOnlyList<string> args, Func<IntPtr?>? capture)
    {
        var options = ParseArgs(args);
        if (TryReadExplicitHwnd(options) is not null)
        {
            return null;
        }

        var route = FirstNonEmpty(options.GetValueOrDefault("route"), "app-window");
        if (!route.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var hwnd = capture is null ? CaptureVisibleAncestorWindow() : capture();
            return hwnd is null || hwnd == IntPtr.Zero ? IntPtr.Zero : hwnd;
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>解析 <c>--hwnd</c>。支持十进制与 <c>0x</c> 十六进制；裸标志（值为 true）视为未传入。</summary>
    private static long? TryReadExplicitHwnd(IReadOnlyDictionary<string, string> options)
    {
        if (!options.TryGetValue("hwnd", out var text) || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)
            && hex > 0)
        {
            return hex;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            return number;
        }

        return null;
    }

    private static Dictionary<int, ParentLink> ReadParentProcessMap()
    {
        var map = new Dictionary<int, ParentLink>();
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return map;
        }

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry))
            {
                return map;
            }

            do
            {
                var pid = unchecked((int)entry.th32ProcessID);
                map[pid] = new ParentLink(unchecked((int)entry.th32ParentProcessID), entry.szExeFile ?? string.Empty);
                entry.dwSize = (uint)Marshal.SizeOf<ProcessEntry32>();
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return map;
    }

    internal static IntPtr TryReadMainWindow(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            try
            {
                // 句柄缓存可能仍是 0。进程已退出时 Refresh 会抛，吞掉后仍尝试读一次。
                process.Refresh();
            }
            catch (Exception)
            {
            }

            return process.MainWindowHandle;
        }
        catch (Exception)
        {
            return IntPtr.Zero;
        }
    }

    private static bool SafeIsWindowVisible(IntPtr hwnd)
    {
        try
        {
            return hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsNeverFocusProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var name = processName.Trim();
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("agentcue", StringComparison.OrdinalIgnoreCase)
            || name.Equals("agentcue.app", StringComparison.OrdinalIgnoreCase);
    }

    private const uint Th32CsSnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);


    public static Dictionary<string, string> ParseArgs(IReadOnlyList<string> args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var key = arg[2..];
            var separator = key.IndexOf('=');
            if (separator > 0)
            {
                values[key[..separator]] = key[(separator + 1)..];
                continue;
            }

            if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                values[key] = args[i + 1];
                i++;
                continue;
            }

            values[key] = "true";
        }

        return values;
    }

    public static string? ExtractWorkspace(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return FirstNonEmpty(
            NormalizePath(AsString(root["workspace"])),
            FirstWorkspaceRoot(root),
            NormalizePath(AsString(root["cwd"])),
            NormalizePath(AsString(root["project_dir"])),
            NormalizePath(AsString(root["projectPath"])));
    }

    private static string? FirstWorkspaceRoot(JsonObject root)
    {
        if (root["workspace_roots"] is not JsonArray roots)
        {
            return null;
        }

        foreach (var entry in roots)
        {
            var value = entry switch
            {
                JsonValue scalar when scalar.TryGetValue<string>(out var text) => text,
                JsonObject obj => FirstNonEmpty(
                    AsString(obj["path"]),
                    AsString(obj["uri"]),
                    AsString(obj["folder"]),
                    AsString(obj["name"])),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(value))
            {
                return NormalizePath(value);
            }
        }

        return null;
    }

    public static string? ExtractContextKey(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        // generation_id 每个工具步骤都会变，只能在没有会话级 ID 时兜底。
        var session = FirstNonEmpty(
            AsString(root["conversation_id"]),
            AsString(root["conversationId"]),
            AsString(root["composer_id"]),
            AsString(root["composerId"]),
            AsString(root["session_id"]),
            AsString(root["sessionId"]),
            AsString(root["task_id"]),
            AsString(root["taskId"]),
            AsString(root["generation_id"]),
            AsString(root["generationId"]));
        return string.IsNullOrWhiteSpace(session) ? null : session;
    }

    public static string? ExtractSession(JsonNode? node)
    {
        return ExtractContextKey(node);
    }

    /// <summary>只取用户自己写下的提示词，不含助手回复。</summary>
    private static string? ExtractUserPrompt(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return FirstNonEmpty(
            AsString(root["prompt"]),
            AsString(root["message"]),
            AsString(root["query"]),
            AsString(root["text"]),
            AsString(root["user_prompt"]),
            AsString(root["userPrompt"]));
    }

    /// <summary>上游显式传入的会话标题。通用兜底词由 <see cref="BuildConversationTitle"/> 排除。</summary>
    private static string? ExtractUpstreamConversationTitle(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return FirstNonEmpty(
            AsString(root["conversation_title"]),
            AsString(root["conversationTitle"]),
            AsString(root["session_title"]),
            AsString(root["sessionTitle"]),
            AsString(root["chat_title"]),
            AsString(root["chatTitle"]));
    }

    /// <summary>用户提示词。工作区目录名不算提示词，避免把静默钩子误判成真实任务。</summary>
    private static string? ExtractPrompt(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return FirstNonEmpty(
            AsString(root["prompt"]),
            AsString(root["message"]),
            AsString(root["query"]),
            AsString(root["text"]),
            AsString(root["user_prompt"]),
            AsString(root["userPrompt"]),
            AsString(root["last-assistant-message"]),
            AsString(root["last_assistant_message"]));
    }

    /// <summary>
    /// Cursor 兼容加载 <c>~/.claude/settings.json</c> 时会再打一条 claude 上报。
    /// 标准输入带 Cursor 钩子字段，或祖先链里有 Cursor 且没有真实 claude 进程时丢弃。
    /// 在 Cursor 终端里手动跑起的 claude（链上有 claude、且没有那些字段）照常放行。
    /// </summary>
    private static bool IsCursorCrossReadClaude(
        string source,
        JsonNode? stdin,
        IReadOnlyList<string>? ancestorProcessNames,
        Func<string, string?>? readEnv = null)
    {
        if (!source.Equals("claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (HasCursorHookFields(stdin))
        {
            return true;
        }

        var hasCursor = false;
        var hasClaude = false;
        if (ancestorProcessNames is not null)
        {
            foreach (var name in ancestorProcessNames)
            {
                if (IsProcessNamed(name, "cursor"))
                {
                    hasCursor = true;
                }

                if (IsProcessNamed(name, "claude"))
                {
                    hasClaude = true;
                }
            }
        }

        if (hasClaude)
        {
            return false;
        }

        if (hasCursor)
        {
            return true;
        }

        // 祖先链因中间 shell 退出而断链时，用 Cursor 注入的进程环境变量兜底识别跨读。
        // 生产路径由 RunAsync 显式传入 Environment.GetEnvironmentVariable；
        // 单元测试不传时不读取宿主真实环境变量，保证在 Cursor 内跑测试也零污染。
        if (readEnv is not null)
        {
            return HasCursorEnvironment(readEnv);
        }

        return false;
    }

    private static bool HasCursorEnvironment(Func<string, string?> readEnv)
    {
        try
        {
            string[] cursorKeys = ["CURSOR_TRACE_ID", "CURSOR_CLI", "CURSOR_AGENT", "CURSOR_SESSION_ID"];
            foreach (var key in cursorKeys)
            {
                if (!string.IsNullOrWhiteSpace(readEnv(key)))
                {
                    return true;
                }
            }

            var termProgram = readEnv("TERM_PROGRAM");
            return !string.IsNullOrWhiteSpace(termProgram)
                && termProgram.Equals("cursor", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool HasCursorHookFields(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return false;
        }

        foreach (var property in root)
        {
            if (!property.Key.Equals("cursor_version", StringComparison.OrdinalIgnoreCase)
                && !property.Key.Equals("cursorVersion", StringComparison.OrdinalIgnoreCase)
                && !property.Key.Equals("composer_id", StringComparison.OrdinalIgnoreCase)
                && !property.Key.Equals("composerId", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(AsString(property.Value)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsProcessNamed(string? processName, string expected)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var name = Path.GetFileName(processName.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// cursor / claude 的 running 在没有提示词、真实工程目录和工具名时无法对应任务。
    /// 内部 session_id 和「任务执行中」这类兜底标题都不算有效上下文。
    /// 窗口标题已经解析出工程名时保留。
    /// </summary>
    private static bool IsContextlessRunning(
        string source,
        string kind,
        string? prompt,
        string? workspace,
        string? toolName,
        bool titleIsFallback)
    {
        if (!AgentTaskKind.IsRunning(kind))
        {
            return false;
        }

        if (!source.Equals("cursor", StringComparison.OrdinalIgnoreCase)
            && !source.Equals("claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(prompt) || !string.IsNullOrWhiteSpace(toolName))
        {
            return false;
        }

        if (IsEffectiveWorkspace(workspace))
        {
            return false;
        }

        return titleIsFallback;
    }

    private static bool IsEffectiveWorkspace(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return false;
        }

        var trimmed = workspace.Trim().TrimEnd('\\', '/');
        var slash = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        var leaf = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        return leaf.Length > 0 && !IsHiddenConfigDirectoryName(leaf);
    }

    private static string? ExtractToolName(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return AsString(root["tool_name"]);
    }

    public static string? ExtractTitle(JsonNode? node, string? workspace)
    {
        if (node is JsonObject root)
        {
            var message = FirstNonEmpty(
                AsString(root["prompt"]),
                AsString(root["message"]),
                AsString(root["query"]),
                AsString(root["text"]),
                AsString(root["last-assistant-message"]),
                AsString(root["last_assistant_message"]));
            if (!string.IsNullOrWhiteSpace(message))
            {
                return Shorten(message!, 80);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspace))
        {
            var leaf = Path.GetFileName(workspace.TrimEnd('\\', '/'));
            // .claude / .cursor 等是工具自己的配置目录，不是工程名。
            // 没有提示词时交回默认标题，避免灵动岛上出现「.claude」。
            if (!string.IsNullOrWhiteSpace(leaf) && !IsHiddenConfigDirectoryName(leaf))
            {
                return leaf;
            }
        }

        return null;
    }

    /// <summary>
    /// 以点号开头的隐藏目录不能当作任务标题。
    /// 覆盖 <c>.claude</c>、<c>.cursor</c>、<c>.codex</c>、<c>.opencode</c>、<c>.config</c>、<c>.git</c>。
    /// </summary>
    internal static bool IsHiddenConfigDirectoryName(string name)
    {
        return name.Trim().StartsWith('.');
    }

    private static RulesConfig LoadRules(string rulesFilePath)
    {
        try
        {
            if (!File.Exists(rulesFilePath))
            {
                return new RulesConfig();
            }

            return new ConfigLoader().LoadOrCreate(rulesFilePath);
        }
        catch (Exception)
        {
            return new RulesConfig();
        }
    }

    /// <summary>
    /// 仅在 <c>--route terminal</c> 时才做终端探测：其它路由用不到这些线索，
    /// 提前探测只是白白拖慢 <c>--emit</c> 的退出速度。
    /// </summary>
    private static TerminalContextDetector.TerminalContext? ResolveTerminalContext(
        IReadOnlyList<string> args,
        Func<TerminalContextDetector.TerminalContext>? detectTerminal)
    {
        var options = ParseArgs(args);
        var route = FirstNonEmpty(options.GetValueOrDefault("route"), "app-window");
        if (!route.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return detectTerminal is null ? TerminalContextDetector.Detect() : detectTerminal();
        }
        catch (Exception)
        {
            // 探测失败等价于"没有终端线索"，路由层会自行兜底。
            return null;
        }
    }

    private static JsonNode? ParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SourceHint(string source)
    {
        return source switch
        {
            "cursor" => "Cursor",
            "claude" => "WindowsTerminal",
            "codex" => "WindowsTerminal",
            _ => source
        };
    }

    private static string? AsString(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            trimmed = uri.LocalPath;
        }

        return trimmed;
    }

    private static string Shorten(string text, int max)
    {
        var single = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value!;
            }
        }

        return string.Empty;
    }
}
