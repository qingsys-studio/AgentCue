using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCue.Core.Diagnostics;

namespace AgentCue.Collectors.Hooks;

/// <summary>
/// 零脚本钩子集成：把 AgentCue 自身的 <c>--emit</c> 子命令写入各 AI 客户端的配置。
/// 每次启动后台幂等执行，失败只记录诊断日志，绝不阻塞主程序。
/// </summary>
public sealed class AgentHookIntegrator
{
    public const string BackupSuffix = ".agentcue.bak";
    public const string SelfExecutableName = "AgentCue.App.exe";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _executablePath;
    private readonly string _userProfile;
    private readonly Action<string> _log;
    private readonly bool _diagnostics;

    public AgentHookIntegrator(
        string executablePath,
        string? userProfile = null,
        Action<string>? log = null,
        bool diagnosticsEnabled = true,
        string? permissionTitle = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        _executablePath = Path.GetFullPath(executablePath);
        _userProfile = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile;
        _log = log ?? (message => DiagnosticLog.Write("hook", message, diagnosticsEnabled));
        _diagnostics = diagnosticsEnabled;
        PermissionTitle = string.IsNullOrWhiteSpace(permissionTitle)
            ? "OpenCode 等待确认"
            : permissionTitle;
    }

    /// <summary>OpenCode 等待确认时展示的标题（由调用方按当前界面语言传入）。</summary>
    public string PermissionTitle { get; }

    public IReadOnlyList<string> RunAll()
    {
        var results = new List<string>
        {
            Run("cursor", TryIntegrateCursor),
            Run("claude", TryIntegrateClaudeCode),
            Run("codex", TryIntegrateCodex),
            RunOpenCode()
        };
        return results;
    }

    public string CursorHooksPath => Path.Combine(_userProfile, ".cursor", "hooks.json");

    public string ClaudeSettingsPath => Path.Combine(_userProfile, ".claude", "settings.json");

    public string CodexConfigPath => Path.Combine(_userProfile, ".codex", "config.toml");

    public string BuildEmitCommand(string source, string route, string windowHint)
    {
        return "\"" + _executablePath + "\" --emit --source " + source + " --route " + route
            + " --window-hint " + windowHint;
    }

    public static string? TryReadCommand(JsonNode? node)
    {
        if (node is not JsonObject obj || obj["command"] is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    public static bool IsAgentCueCommand(string? command)
    {
        return command is not null
            && (command.Contains(SelfExecutableName, StringComparison.OrdinalIgnoreCase)
                || command.Contains("notify-agentcue.ps1", StringComparison.OrdinalIgnoreCase)
                || command.Contains("--emit", StringComparison.OrdinalIgnoreCase));
    }

    private string Run(string name, Func<bool> action)
    {
        try
        {
            var ok = action();
            _log(name + " hook " + (ok ? "ok" : "skipped"));
            return name + ":" + (ok ? "ok" : "skipped");
        }
        catch (Exception ex)
        {
            _log(name + " hook failed: " + ex.GetType().Name + ": " + ex.Message);
            return name + ":error";
        }
    }

    private bool TryIntegrateCursor()
    {
        var directory = Path.Combine(_userProfile, ".cursor");
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var desired = BuildEmitCommand("cursor", "workspace", "Cursor");
        return MergeStopHook(CursorHooksPath, desired, ensureVersion: true);
    }

    private bool TryIntegrateClaudeCode()
    {
        var directory = Path.Combine(_userProfile, ".claude");
        if (!Directory.Exists(directory))
        {
            return false;
        }

        // 用 terminal 路由：传统 PowerShell 与多开 Windows Terminal 都能精准定位到对应窗口，
        // 比只按进程名匹配的 app-window 更可靠。旧的 app-window 条目会被自动迁移。
        var desired = BuildEmitCommand("claude", "terminal", "WindowsTerminal");
        return MergeStopHook(ClaudeSettingsPath, desired, ensureVersion: false);
    }

    /// <summary>
    /// OpenCode 插件托管：目录探测与幂等写入全部交给 <see cref="OpenCodeHookAdapter"/>。
    /// 三态结果需要原样上报（<c>opencode:ok</c> / <c>opencode:not-found</c> / <c>opencode:error</c>），
    /// 因此不走通用的 <c>Run</c> 包装，否则"未安装"会被误报成 <c>skipped</c>。
    /// </summary>
    private string RunOpenCode()
    {
        try
        {
            var adapter = new OpenCodeHookAdapter(
                _executablePath,
                _userProfile,
                Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
                log: _log,
                permissionTitle: PermissionTitle);
            return adapter.Run();
        }
        catch (Exception ex)
        {
            _log("opencode hook failed: " + ex.GetType().Name + ": " + ex.Message);
            return OpenCodeHookAdapter.ErrorResult;
        }
    }

    private bool MergeStopHook(string path, string desiredCommand, bool ensureVersion)
    {
        JsonObject root;
        var existed = File.Exists(path);
        if (!existed)
        {
            root = new JsonObject();
            if (ensureVersion)
            {
                root["version"] = 1;
            }
        }
        else
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(
                    File.ReadAllText(path),
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
            }
            catch (JsonException ex)
            {
                _log(Path.GetFileName(path) + " 解析失败，已中止写入: " + ex.Message);
                return false;
            }

            if (parsed is not JsonObject existing)
            {
                _log(Path.GetFileName(path) + " 根节点不是对象，已中止写入。");
                return false;
            }

            root = existing;
        }

        if (!TryGetStopArray(root, out var stop))
        {
            return false;
        }

        var matched = false;
        var changed = false;
        foreach (var node in stop)
        {
            var command = TryReadCommand(node);
            if (!IsAgentCueCommand(command))
            {
                continue;
            }

            matched = true;
            if (string.Equals(command, desiredCommand, StringComparison.Ordinal))
            {
                continue;
            }

            node!["command"] = desiredCommand;
            changed = true;
        }

        if (matched && !changed)
        {
            return true;
        }

        if (!matched)
        {
            stop.Add(new JsonObject { ["command"] = desiredCommand });
        }

        WriteJson(path, root, existed);
        return true;
    }

    private bool TryGetStopArray(JsonObject root, out JsonArray stop)
    {
        stop = new JsonArray();
        if (root["hooks"] is null)
        {
            var hooks = new JsonObject { ["stop"] = stop };
            root["hooks"] = hooks;
            return true;
        }

        if (root["hooks"] is not JsonObject hooksObject)
        {
            _log("hooks 节点不是对象，已中止写入。");
            return false;
        }

        if (hooksObject["stop"] is null)
        {
            hooksObject["stop"] = stop;
            return true;
        }

        if (hooksObject["stop"] is not JsonArray existing)
        {
            _log("stop 钩子不是数组，已中止写入。");
            return false;
        }

        stop = existing;
        return true;
    }

    /// <summary>
    /// 卸载清理：从四类外部工具中移除所有 AgentCue 挂载项。
    /// <para>
    /// 严格只删除带 AgentCue 标识的条目（<see cref="IsAgentCueCommand"/> 或
    /// <see cref="OpenCodeHookAdapter.ManagedMarker"/>），用户自有配置一字不改。
    /// </para>
    /// 每个工具有三态结果：<c>cursor:removed</c> / <c>cursor:clean</c>（无命中）/ <c>cursor:error</c>。
    /// </summary>
    public IReadOnlyList<string> RemoveAll()
    {
        return
        [
            RemoveOne("cursor", () => RemoveStopHook(CursorHooksPath, rewriteWhenEmpty: false)),
            RemoveOne("claude", () => RemoveStopHook(ClaudeSettingsPath, rewriteWhenEmpty: false)),
            RemoveOne("codex", RemoveCodexNotify),
            RemoveOne("opencode", RemoveOpenCodePlugin)
        ];
    }

    private string RemoveOne(string name, Func<bool> action)
    {
        try
        {
            var removed = action();
            var result = name + (removed ? ":removed" : ":clean");
            _log("hook cleanup " + result);
            return result;
        }
        catch (Exception ex)
        {
            _log(name + " hook cleanup failed: " + ex.GetType().Name + ": " + ex.Message);
            return name + ":error";
        }
    }

    /// <summary>
    /// 从 <c>hooks.stop</c>（Claude 用大写的 <c>Stop</c> 也一并处理）中移除 AgentCue 条目。
    /// 只删命中的元素，其余钩子与整个文件的其他字段原样保留。
    /// </summary>
    internal static bool PruneStopArray(JsonObject root)
    {
        if (root["hooks"] is not JsonObject hooks)
        {
            return false;
        }

        var removedAny = false;
        foreach (var key in new[] { "stop", "Stop" })
        {
            if (hooks[key] is not JsonArray stop)
            {
                continue;
            }

            // 倒序删除，避免索引位移。
            for (var i = stop.Count - 1; i >= 0; i--)
            {
                if (IsAgentCueCommand(TryReadCommand(stop[i])))
                {
                    stop.RemoveAt(i);
                    removedAny = true;
                }
            }
        }

        return removedAny;
    }

    private bool RemoveStopHook(string path, bool rewriteWhenEmpty)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        JsonObject root;
        try
        {
            var parsed = ParseJsonObject(path);
            if (parsed is null)
            {
                _log(Path.GetFileName(path) + " 解析失败，已跳过清理");
                return false;
            }

            root = parsed;
        }
        catch (Exception ex)
        {
            _log(Path.GetFileName(path) + " 读取失败，已跳过清理: " + ex.GetType().Name);
            return false;
        }

        if (!PruneStopArray(root))
        {
            return false;
        }

        // 清理是"减法"：即使数组空了也保留文件与其余字段，
        // 避免把用户放在同一文件里的权限/模型等设置一起抹掉。
        _ = rewriteWhenEmpty;
        WriteJson(path, root, backup: true);
        return true;
    }

    private JsonObject? ParseJsonObject(string path)
    {
        try
        {
            var parsed = JsonNode.Parse(
                File.ReadAllText(path),
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            return parsed as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Codex：仅当 <c>notify</c> 行命中 AgentCue 标识时移除该键；
    /// 用户自定义的 notify 原样保留。
    /// </summary>
    private bool RemoveCodexNotify()
    {
        var path = CodexConfigPath;
        if (!File.Exists(path))
        {
            return false;
        }

        string existing;
        try
        {
            existing = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            _log("codex config unreadable, skip cleanup: " + ex.GetType().Name);
            return false;
        }

        var notifyValue = FindTomlValue(existing, "notify");
        if (notifyValue is null || !IsAgentCueCommand(notifyValue))
        {
            return false;
        }

        var cleaned = RemoveTomlKey(existing, "notify");
        var builder = new StringBuilder(cleaned);
        if (builder.Length > 0)
        {
            builder.Append('\n');
        }

        WriteTextAtomically(path, builder.ToString());
        _log("codex notify removed");
        return true;
    }

    private bool RemoveOpenCodePlugin()
    {
        var adapter = new OpenCodeHookAdapter(
            _executablePath,
            _userProfile,
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            log: _log);
        return adapter.RemoveAll();
    }

    private static void WriteTextAtomically(string path, string content)
    {
        try
        {
            File.Copy(path, path + BackupSuffix, overwrite: true);
        }
        catch (Exception)
        {
            // 备份失败不阻断清理。
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private void WriteJson(string path, JsonObject root, bool backup)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (backup)
        {
            File.Copy(path, path + BackupSuffix, overwrite: true);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private bool TryIntegrateCodex()
    {
        var directory = Path.Combine(_userProfile, ".codex");
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var path = CodexConfigPath;
        var existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        // terminal 路由：多开终端时仍能精准定位到发起任务的窗口。
        // 用 TOML 基本字符串 "...": 单引号字面量遇到用户名含 ' （如 O'Brien）会截断语句。
        var desired = "notify = [\"" + EscapeTomlBasicString(_executablePath) + "\", \"--emit\", \"--source\", \"codex\", \"--route\", \"terminal\", \"--window-hint\", \"WindowsTerminal\"]";
        var existingNotify = FindTomlValue(existing, "notify");
        if (existingNotify is not null)
        {
            var isOurNotify = existingNotify.Contains(SelfExecutableName, StringComparison.OrdinalIgnoreCase)
                && existingNotify.Contains("--emit", StringComparison.OrdinalIgnoreCase);
            if (isOurNotify)
            {
                // 已是 AgentCue 写入的旧式 app-window / 单引号配置时，覆盖为新形式完成迁移。
                if (existingNotify.Contains("\"--route\", \"terminal\"", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                _log("codex notify 升级为 terminal 路由与基本字符串形式");
            }
            else
            {
                _log("codex notify 已由用户自定义，跳过: " + existingNotify);
                return false;
            }
        }

        // 无论是"原本没有 notify"还是"迁移旧路由"，都要先摘掉旧行再追加新行。
        var cleaned = RemoveTomlKey(existing, "notify");
        var builder = new StringBuilder(cleaned);
        if (builder.Length > 0 && builder[^1] != '\n')
        {
            builder.Append('\n');
        }

        if (existing.Length == 0)
        {
            builder.Append("# Managed by AgentCue. This section is appended automatically.\n");
        }

        builder.Append(desired).Append('\n');
        if (File.Exists(path))
        {
            File.Copy(path, path + BackupSuffix, overwrite: true);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, builder.ToString(), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        _log("codex notify 已写入当前可执行文件");
        return true;
    }

    /// <summary>
    /// 转义为 TOML 基本字符串（<c>"..."</c>）的内容部分。
    /// 反斜杠必须转义为 <c>\\</c>，双引号转义为 <c>\"</c>；
    /// 其余控制字符按 TOML 规范转成 <c>\uXXXX</c>。
    /// </summary>
    public static string EscapeTomlBasicString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (ch < 0x20 || ch == 0x7F)
                    {
                        builder.Append("\\u").Append(((int)ch).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private static string? FindTomlValue(string text, string key)    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(key, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = trimmed[key.Length..].TrimStart();
            if (!rest.StartsWith("=", StringComparison.Ordinal))
            {
                continue;
            }

            var value = rest[1..].Trim();
            var comment = value.IndexOf('#');
            if (comment >= 0)
            {
                value = value[..comment].Trim();
            }

            return value.Length == 0 ? null : value;
        }

        return null;
    }

    private static string RemoveTomlKey(string text, string key)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(key, StringComparison.Ordinal)
                && trimmed[key.Length..].TrimStart().StartsWith("=", StringComparison.Ordinal))
            {
                continue;
            }

            kept.Add(line);
        }

        var result = string.Join('\n', kept);
        return result.TrimEnd('\n');
    }
}
