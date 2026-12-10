using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCue.Core.Config;
using AgentCue.Core.Models;
using AgentCue.Core.Storage;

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
        Func<TerminalContextDetector.TerminalContext>? detectTerminal = null)
    {
        try
        {
            var payload = BuildPayload(args, inputJson, ResolveTerminalContext(args, detectTerminal));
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
        TerminalContextDetector.TerminalContext? terminal)
    {
        var options = ParseArgs(args);
        var stdin = ParseJson(inputJson);

        var source = FirstNonEmpty(options.GetValueOrDefault("source"), "emit");
        var route = FirstNonEmpty(options.GetValueOrDefault("route"), "app-window");

        // 终端线索一条都没抓到（父进程已退出、非交互式宿主等）时，
        // 退回 app-window 路由：至少还能靠进程名把提醒点回某个终端，
        // 比让整张卡片点了没反应要好。
        if (route.Equals("terminal", StringComparison.OrdinalIgnoreCase) && terminal is not null && !terminal.HasProcessHint)
        {
            route = "app-window";
        }

        var windowHint = FirstNonEmpty(options.GetValueOrDefault("window-hint"), SourceHint(source));
        var workspace = FirstNonEmpty(
            options.GetValueOrDefault("workspace"),
            ExtractWorkspace(stdin),
            terminal?.WorkspacePath);
        var title = FirstNonEmpty(options.GetValueOrDefault("title"), ExtractTitle(stdin, workspace));
        var kind = ResolveKind(options);
        if (string.IsNullOrWhiteSpace(title))
        {
            // 执行中 / 待确认都不能谎报"任务已完成"，否则卡片文案自相矛盾。
            title = DefaultTitleForKind(kind);
        }

        var session = ExtractSession(stdin);
        var subtitle = FirstNonEmpty(options.GetValueOrDefault("subtitle"), session);
        var contextKey = FirstNonEmpty(
            options.GetValueOrDefault("context-key"),
            workspace,
            ExtractContextKey(stdin),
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

        if (route.Equals("app-window", StringComparison.OrdinalIgnoreCase))
        {
            payload["RoutePayload"]!["appHint"] = windowHint;
            payload["RoutePayload"]!["titleHint"] = title;
        }
        else if (route.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            ApplyTerminalContext(payload["RoutePayload"]!.AsObject(), terminal);
        }

        return payload;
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
            return "等待确认";
        }

        return LocalizedDefault("Emit.CompletedTitle");
    }

    /// <summary>取一条不落盘的本地化默认标题。中文 / 英文跟随当前 UI 文化。</summary>
    private static string LocalizedDefault(string key)
    {
        var hint = CultureInfo.CurrentUICulture.Name;
        var localization = new LocalizationService("auto", persist: null, regionHint: () => hint);
        return localization.Get(key);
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

        if (root["workspace_roots"] is JsonArray roots)
        {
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
                    return NormalizePath(value!);
                }
            }
        }

        return FirstNonEmpty(
            NormalizePath(AsString(root["cwd"])),
            NormalizePath(AsString(root["workspace"])),
            NormalizePath(AsString(root["project_dir"])));
    }

    public static string? ExtractContextKey(JsonNode? node)
    {
        if (node is not JsonObject root)
        {
            return null;
        }

        return FirstNonEmpty(
            AsString(root["conversation_id"]),
            AsString(root["session_id"]),
            AsString(root["generation_id"]),
            AsString(root["task_id"]),
            AsString(root["composer_id"]));
    }

    public static string? ExtractSession(JsonNode? node)
    {
        return ExtractContextKey(node);
    }

    public static string? ExtractTitle(JsonNode? node, string? workspace)
    {
        if (node is JsonObject root)
        {
            var message = FirstNonEmpty(
                AsString(root["last-assistant-message"]),
                AsString(root["last_assistant_message"]),
                AsString(root["message"]),
                AsString(root["prompt"]));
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
