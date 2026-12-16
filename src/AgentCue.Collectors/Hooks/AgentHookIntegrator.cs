using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Models;

namespace AgentCue.Collectors.Hooks;

/// <summary>
/// 零脚本钩子集成：把 AgentCue 自身的 <c>--emit</c> 子命令写入各 AI 客户端的配置。
/// 每次启动后台幂等执行，失败只记录诊断日志，绝不阻塞主程序。
/// </summary>
public sealed class AgentHookIntegrator
{
    public const string BackupSuffix = ".agentcue.bak";
    public const string SelfExecutableName = "AgentCue.App.exe";

    /// <summary>
    /// Claude Code 的 Notification 钩子匹配的事件：权限询问、补充信息询问、智能体需要输入。
    /// 这三个事件都意味着"轮到用户操作"，因此统一以 <c>action-required</c> 上报。
    /// </summary>
    public const string ClaudeNotificationMatcher = "permission_prompt|elicitation_dialog|agent_needs_input";

    /// <summary>Claude Code 官方事件名使用大写 <c>Stop</c> / <c>Notification</c>；清理时还会兼容小写历史键。</summary>
    public const string StopKey = "Stop";

    public const string NotificationKey = "Notification";

    /// <summary>用户提交提示时上报 running。官方事件名，无 matcher。</summary>
    public const string UserPromptSubmitKey = "UserPromptSubmit";

    /// <summary>停止失败时上报 action-required。官方事件名，无 matcher。</summary>
    public const string StopFailureKey = "StopFailure";

    /// <summary>Claude Code 工具调用开始。等待决定被用户处理后，用它把卡片翻回 running。</summary>
    public const string PreToolUseKey = "PreToolUse";

    /// <summary>Claude Code 工具调用结束。仍处于本轮执行中，继续上报 running 心跳。</summary>
    public const string PostToolUseKey = "PostToolUse";

    /// <summary>Cursor 工具调用前的 running 心跳，与 Claude 的 PreToolUse 对齐。</summary>
    public const string CursorPreToolUseKey = "preToolUse";

    /// <summary>Cursor 工具调用后的 running 心跳。</summary>
    public const string CursorPostToolUseKey = "postToolUse";

    /// <summary>Cursor 扁平钩子：提交提示前上报 running。</summary>
    public const string BeforeSubmitPromptKey = "beforeSubmitPrompt";

    /// <summary>官方命令型 hook 的 <c>type</c> 取值。</summary>
    public const string CommandHookType = "command";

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
            Run("antigravity", TryIntegrateAntigravity),
            RunOpenCode()
        };
        return results;
    }

    public string CursorHooksPath => Path.Combine(_userProfile, ".cursor", "hooks.json");

    public string ClaudeSettingsPath => Path.Combine(_userProfile, ".claude", "settings.json");

    public string CodexConfigPath => Path.Combine(_userProfile, ".codex", "config.toml");

    /// <summary>
    /// Antigravity 全局钩子。官方文档的位置是 <c>~/.gemini/config/hooks.json</c>，
    /// 不是 <c>settings.json</c>（CLI 明确不从 settings 加载钩子）。
    /// </summary>
    public string AntigravityHooksPath => Path.Combine(_userProfile, ".gemini", "config", "hooks.json");

    public const string AntigravityHookName = "agentcue";

    public string BuildEmitCommand(string source, string route, string windowHint)
    {
        return "\"" + _executablePath + "\" --emit --source " + source + " --route " + route
            + " --window-hint " + windowHint;
    }

    /// <summary>
    /// 构造等待用户确认时使用的 <c>--emit</c> 命令。除 <c>--kind action-required</c> 外
    /// 与完成钩子完全一致，保证路由与上下文解析走同一条路径。
    /// </summary>
    public string BuildActionRequiredCommand(string source, string route)
    {
        return "\"" + _executablePath + "\" --emit --source " + source + " --route " + route
            + " --kind " + AgentTaskKind.ActionRequired;
    }

    /// <summary>
    /// Claude Code <c>Stop</c> 钩子的规范命令（不含 <c>--window-hint</c>）：
    /// 路由固定为 terminal，窗口线索由 <c>--emit</c> 现场探测，无需外部再传。
    /// </summary>
    public string BuildClaudeStopCommand()
    {
        return "\"" + _executablePath + "\" --emit --source claude --route terminal";
    }

    /// <summary>Claude Code <c>Notification</c> 钩子的规范命令：在完成命令基础上追加待确认语义。</summary>
    public string BuildClaudeNotificationCommand()
    {
        return BuildClaudeStopCommand() + " --kind " + AgentTaskKind.ActionRequired;
    }

    /// <summary>Claude Code <c>UserPromptSubmit</c>：任务开始执行，上报 running。</summary>
    public string BuildClaudeRunningCommand()
    {
        return BuildClaudeStopCommand() + " --kind " + AgentTaskKind.Running;
    }

    /// <summary>Claude Code <c>StopFailure</c>：停止失败，按待确认上报。</summary>
    public string BuildClaudeStopFailureCommand()
    {
        return BuildClaudeStopCommand() + " --kind " + AgentTaskKind.ActionRequired;
    }

    /// <summary>Cursor <c>beforeSubmitPrompt</c>：提交前提示，上报 running，路由保持 workspace。</summary>
    public string BuildCursorRunningCommand()
    {
        return BuildEmitCommand("cursor", "workspace", "Cursor") + " --kind " + AgentTaskKind.Running;
    }

    /// <summary>Antigravity <c>PreInvocation</c>：模型调用前上报 running。</summary>
    public string BuildAntigravityRunningCommand()
    {
        return BuildEmitCommand("antigravity", "workspace", "Antigravity") + " --kind " + AgentTaskKind.Running;
    }

    /// <summary>Antigravity <c>Stop</c>：执行循环结束时上报 completed。</summary>
    public string BuildAntigravityCompletedCommand()
    {
        return BuildEmitCommand("antigravity", "workspace", "Antigravity");
    }

    public static string? TryReadCommand(JsonNode? node)
    {
        if (node is not JsonObject obj || obj["command"] is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    /// <summary>
    /// 当前托管命令必须同时带 AgentCue 可执行特征与 <c>--emit</c>。
    /// 只含 <c>--emit</c> 的用户自定义命令在卸载时不能被误删。
    /// 旧版 <c>notify-agentcue.ps1</c> 没有 <c>--emit</c>，仍单独识别以便迁移。
    /// </summary>
    public static bool IsAgentCueCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (command.Contains("notify-agentcue.ps1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return command.Contains("--emit", StringComparison.OrdinalIgnoreCase)
            && command.Contains("AgentCue", StringComparison.OrdinalIgnoreCase);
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

        var stopCommand = BuildEmitCommand("cursor", "workspace", "Cursor");
        return MergeFlatHooks(
            CursorHooksPath,
            ensureVersion: true,
            (key: "stop", command: stopCommand),
            (key: BeforeSubmitPromptKey, command: BuildCursorRunningCommand()),
            (key: CursorPreToolUseKey, command: BuildCursorRunningCommand()),
            (key: CursorPostToolUseKey, command: BuildCursorRunningCommand()));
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
        var stopCommand = BuildClaudeStopCommand();

        // 除 Stop 之外，还要挂官方 Notification 钩子：Claude Code 的权限询问 / 补充信息询问
        // 不是"任务完成"，而是"等你操作"，必须单独以 action-required 上报，
        // 否则用户在终端里干等到超时也不会收到任何提醒。
        var notificationCommand = BuildClaudeNotificationCommand();
        return MergeClaudeHooks(
            ClaudeSettingsPath,
            stopCommand,
            notificationCommand,
            BuildClaudeRunningCommand(),
            BuildClaudeStopFailureCommand());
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

    /// <summary>
    /// Cursor 的 <c>hooks.json</c> 使用扁平结构（数组元素直接是 <c>{ "command": ... }</c>），
    /// 这里保持原样不动；只有 Claude Code 走官方两层嵌套格式。
    /// 一次写入维护 <c>stop</c> 与 <c>beforeSubmitPrompt</c>，内容不变时不落盘。
    /// </summary>
    private bool MergeFlatHooks(
        string path,
        bool ensureVersion,
        params (string key, string command)[] entries)
    {
        if (!TryLoadRootObject(path, ensureVersion, out var root, out var existed))
        {
            return false;
        }

        if (!TryGetHooksObject(root, out var hooks))
        {
            return false;
        }

        var changed = false;
        foreach (var (key, command) in entries)
        {
            if (!MergeCommandArray(hooks, key, command, matcher: null, path, out var oneChanged))
            {
                return false;
            }

            changed |= oneChanged;
        }

        if (changed || !existed)
        {
            WriteJson(path, root, existed);
        }

        return true;
    }

    /// <summary>
    /// Claude Code (<c>~/.claude/settings.json</c>) 的钩子托管：
    /// 严格按官方两层嵌套格式维护 <c>hooks.Stop</c>、<c>hooks.Notification</c>、
    /// <c>hooks.UserPromptSubmit</c>、<c>hooks.StopFailure</c>、
    /// <c>hooks.PreToolUse</c> 与 <c>hooks.PostToolUse</c>。
    /// <list type="bullet">
    ///   <item>旧版 AgentCue 写入的小写 <c>stop</c> 条目会被迁移清理（仅清 AgentCue 条目）。</item>
    ///   <item>旧版扁平条目（<c>{ "command": ... }</c> / <c>{ "matcher": ..., "command": ... }</c>）
    ///         就地升级为嵌套格式，不会留下重复项。</item>
    ///   <item>用户在同一数组或同一 matcher 组里配置的自有 hook 一律保留。</item>
    /// </list>
    /// </summary>
    private bool MergeClaudeHooks(
        string path,
        string stopCommand,
        string notificationCommand,
        string runningCommand,
        string stopFailureCommand)
    {
        if (!TryLoadRootObject(path, ensureVersion: false, out var root, out var existed))
        {
            return false;
        }

        if (!TryGetHooksObject(root, out var hooks))
        {
            return false;
        }

        var changed = MigrateLegacyClaudeStopKey(hooks);

        if (!MergeClaudeEvent(hooks, StopKey, stopCommand, matcher: null, path, out var stopChanged))
        {
            return false;
        }

        if (!MergeClaudeEvent(
                hooks,
                NotificationKey,
                notificationCommand,
                ClaudeNotificationMatcher,
                path,
                out var notificationChanged))
        {
            return false;
        }

        if (!MergeClaudeEvent(hooks, UserPromptSubmitKey, runningCommand, matcher: null, path, out var runningChanged))
        {
            return false;
        }

        if (!MergeClaudeEvent(hooks, StopFailureKey, stopFailureCommand, matcher: null, path, out var failureChanged))
        {
            return false;
        }

        // 用户批准后工具重新执行：同一条 running 命令，幂等写入，内容不变不落盘。
        if (!MergeClaudeEvent(hooks, PreToolUseKey, runningCommand, matcher: null, path, out var preToolChanged))
        {
            return false;
        }

        if (!MergeClaudeEvent(hooks, PostToolUseKey, runningCommand, matcher: null, path, out var postToolChanged))
        {
            return false;
        }

        changed |= stopChanged | notificationChanged | runningChanged | failureChanged
            | preToolChanged | postToolChanged;
        if (changed || !existed)
        {
            WriteJson(path, root, existed);
        }

        return true;
    }

    /// <summary>
    /// 旧版把小写 <c>stop</c> 当作事件键写入（官方是大写 <c>Stop</c>）。
    /// 这里只摘掉其中的 AgentCue 条目；如果清空后整个键就是历史残留，则一并删除，
    /// 避免与官方 <c>Stop</c> 并存让用户困惑。用户自己的其它条目原样保留。
    /// </summary>
    private static bool MigrateLegacyClaudeStopKey(JsonObject hooks)
    {
        if (hooks["stop"] is not JsonArray legacy)
        {
            return false;
        }

        var removed = false;
        for (var i = legacy.Count - 1; i >= 0; i--)
        {
            if (legacy[i] is JsonObject entry && StripAgentCueFromEntry(entry))
            {
                removed = true;
                if (IsEntryEmpty(entry))
                {
                    legacy.RemoveAt(i);
                }
            }
        }

        if (removed && legacy.Count == 0)
        {
            hooks.Remove("stop");
        }

        return removed;
    }

    /// <summary>
    /// 幂等维护一个 Claude 事件数组（<c>Stop</c> / <c>Notification</c>）。
    /// 所有 AgentCue 条目（含旧扁平形态）先摘除，再写入一条规范的嵌套分组；
    /// 第一个被摘除的槽位用于回填，保证数组顺序稳定、不产生重复项。
    /// </summary>
    private bool MergeClaudeEvent(
        JsonObject hooks,
        string key,
        string desiredCommand,
        string? matcher,
        string path,
        out bool changed)
    {
        changed = false;
        JsonArray array;
        if (hooks[key] is null)
        {
            array = new JsonArray();
            hooks[key] = array;
        }
        else if (hooks[key] is JsonArray existing)
        {
            array = existing;
        }
        else
        {
            _log(Path.GetFileName(path) + " 的 hooks." + key + " 不是数组，已中止写入。");
            return false;
        }

        // 已经是唯一且规范的条目：完全不动，连写盘都省掉（幂等 + 不刷 mtime）。
        if (TryFindSingleManagedSlot(array, out var onlySlot)
            && array[onlySlot] is JsonObject only
            && IsDesiredGroup(only, desiredCommand, matcher))
        {
            return true;
        }

        var slot = -1;
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject entry || !IsAgentCueEntry(entry))
            {
                continue;
            }

            StripAgentCueFromEntry(entry);
            changed = true;

            if (IsEntryEmpty(entry))
            {
                array.RemoveAt(i);
                if (slot < 0)
                {
                    slot = i;
                }

                i--;
            }
        }

        var group = BuildNestedGroup(desiredCommand, matcher);
        if (slot >= 0 && slot <= array.Count)
        {
            array.Insert(slot, group);
        }
        else
        {
            array.Add(group);
        }

        changed = true;
        return true;
    }

    /// <summary>找出数组中唯一的 AgentCue 条目下标；多于一个说明需要去重。</summary>
    private static bool TryFindSingleManagedSlot(JsonArray array, out int slot)
    {
        slot = -1;
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject entry || !IsAgentCueEntry(entry))
            {
                continue;
            }

            if (slot >= 0)
            {
                slot = -1;
                return false;
            }

            slot = i;
        }

        return slot >= 0;
    }

    /// <summary>构造官方两层嵌套分组：<c>{ "matcher": ..., "hooks": [ { "type": "command", "command": ... } ] }</c>。</summary>
    private static JsonObject BuildNestedGroup(string desiredCommand, string? matcher)
    {
        var innerHook = new JsonObject
        {
            ["type"] = CommandHookType,
            ["command"] = desiredCommand
        };

        var group = new JsonObject();
        if (matcher is not null)
        {
            group["matcher"] = matcher;
        }

        group["hooks"] = new JsonArray(innerHook);
        return group;
    }

    /// <summary>条目是否正好是我们想要的标准形态（无扁平命令、单条 command 内层 hook、matcher 一致）。</summary>
    private static bool IsDesiredGroup(JsonObject entry, string desiredCommand, string? matcher)
    {
        if (entry.ContainsKey("command"))
        {
            return false;
        }

        var entryMatcher = TryReadMatcher(entry);
        if (matcher is null ? entryMatcher is not null : !string.Equals(entryMatcher, matcher, StringComparison.Ordinal))
        {
            return false;
        }

        if (entry["hooks"] is not JsonArray inner || inner.Count != 1 || inner[0] is not JsonObject hook)
        {
            return false;
        }

        return string.Equals(TryReadType(hook), CommandHookType, StringComparison.Ordinal)
            && string.Equals(TryReadCommand(hook), desiredCommand, StringComparison.Ordinal);
    }

    public static string? TryReadType(JsonNode? node)
    {
        if (node is not JsonObject obj || obj["type"] is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    /// <summary>
    /// 读取条目里的所有命令：既支持扁平 <c>{ "command": ... }</c>，
    /// 也支持官方嵌套 <c>{ "hooks": [ { "type": "command", "command": ... } ] }</c>。
    /// </summary>
    public static IReadOnlyList<string> ReadEntryCommands(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return [];
        }

        var commands = new List<string>();
        if (TryReadCommand(obj) is { } flat)
        {
            commands.Add(flat);
        }

        if (obj["hooks"] is JsonArray inner)
        {
            foreach (var hook in inner)
            {
                if (TryReadCommand(hook) is { } nested)
                {
                    commands.Add(nested);
                }
            }
        }

        return commands;
    }

    /// <summary>条目里是否含有 AgentCue 托管的命令（扁平或嵌套任一形态）。</summary>
    public static bool IsAgentCueEntry(JsonNode? node)
    {
        foreach (var command in ReadEntryCommands(node))
        {
            if (IsAgentCueCommand(command))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 从条目中摘掉 AgentCue 命令（扁平字段或嵌套内层 hook），返回是否真的删了东西。
    /// 用户自己的命令一律不动。
    /// </summary>
    private static bool StripAgentCueFromEntry(JsonObject entry)
    {
        var removed = false;

        if (IsAgentCueCommand(TryReadCommand(entry)))
        {
            entry.Remove("command");
            removed = true;
        }

        if (entry["hooks"] is JsonArray inner)
        {
            for (var i = inner.Count - 1; i >= 0; i--)
            {
                if (IsAgentCueCommand(TryReadCommand(inner[i])))
                {
                    inner.RemoveAt(i);
                    removed = true;
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// 条目是否已无实质内容（只剩我们写的空壳键）。
    /// 用户若在同一分组里加了别的字段，就视为用户数据、整体保留。
    /// </summary>
    private static bool IsEntryEmpty(JsonObject entry)
    {
        if (!string.IsNullOrWhiteSpace(TryReadCommand(entry)))
        {
            return false;
        }

        if (entry["hooks"] is JsonArray inner && inner.Count > 0)
        {
            return false;
        }

        return entry.All(pair => pair.Key is "hooks" or "matcher" or "type");
    }

    /// <summary>解析 JSON 根对象；失败或根节点不是对象时返回 <c>false</c>（并记日志）。</summary>
    private bool TryLoadRootObject(string path, bool ensureVersion, out JsonObject root, out bool existed)
    {
        existed = File.Exists(path);
        if (!existed)
        {
            root = new JsonObject();
            if (ensureVersion)
            {
                root["version"] = 1;
            }

            return true;
        }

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
            root = new JsonObject();
            return false;
        }

        if (parsed is not JsonObject existing)
        {
            _log(Path.GetFileName(path) + " 根节点不是对象，已中止写入。");
            root = new JsonObject();
            return false;
        }

        root = existing;
        return true;
    }

    /// <summary>
    /// 幂等维护一个 "由 AgentCue 管理的命令数组"（扁平结构，Cursor 用）。
    /// </summary>
    /// <param name="hooks">已确认是对象的 <c>hooks</c> 节点。</param>
    /// <param name="key">数组键名（<c>stop</c> / <c>Notification</c>）。</param>
    /// <param name="desiredCommand">期望写入的完整命令行。</param>
    /// <param name="matcher">非空时同时维护 <c>matcher</c> 字段。</param>
    /// <param name="path">仅用于日志中的文件名。</param>
    /// <param name="changed">是否需要把结果写回磁盘（内容确实变化时才写，保证幂等且不刷 mtime）。</param>
    /// <returns>结构合法且可以继续时返回 <c>true</c>。</returns>
    private bool MergeCommandArray(
        JsonObject hooks,
        string key,
        string desiredCommand,
        string? matcher,
        string path,
        out bool changed)
    {
        changed = false;
        JsonArray array;
        if (hooks[key] is null)
        {
            array = new JsonArray();
            hooks[key] = array;
        }
        else if (hooks[key] is JsonArray existing)
        {
            array = existing;
        }
        else
        {
            _log(Path.GetFileName(path) + " 的 hooks." + key + " 不是数组，已中止写入。");
            return false;
        }

        var matched = false;
        foreach (var node in array)
        {
            var command = TryReadCommand(node);
            if (!IsAgentCueCommand(command))
            {
                continue;
            }

            matched = true;
            if (!string.Equals(command, desiredCommand, StringComparison.Ordinal))
            {
                node!["command"] = desiredCommand;
                changed = true;
            }

            if (matcher is not null
                && !string.Equals(TryReadMatcher(node), matcher, StringComparison.Ordinal))
            {
                node!["matcher"] = matcher;
                changed = true;
            }
        }

        if (!matched)
        {
            var entry = matcher is null
                ? new JsonObject { ["command"] = desiredCommand }
                : new JsonObject { ["matcher"] = matcher, ["command"] = desiredCommand };
            array.Add(entry);
            changed = true;
        }

        return true;
    }

    public static string? TryReadMatcher(JsonNode? node)
    {
        if (node is not JsonObject obj || obj["matcher"] is not JsonValue value)
        {
            return null;
        }

        return value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    /// <summary>
    /// 取（必要时创建）<c>hooks</c> 对象。结构被外部改成非对象时记日志并返回 <c>false</c>。
    /// </summary>
    private bool TryGetHooksObject(JsonObject root, out JsonObject hooks)
    {
        if (root["hooks"] is null)
        {
            hooks = new JsonObject();
            root["hooks"] = hooks;
            return true;
        }

        if (root["hooks"] is not JsonObject existing)
        {
            _log("hooks 节点不是对象，已中止写入。");
            hooks = new JsonObject();
            return false;
        }

        hooks = existing;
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
            RemoveOne("antigravity", RemoveAntigravityHooks),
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
    /// 移除 <c>hooks.stop</c> / <c>Stop</c> / <c>Notification</c> / <c>notification</c> 中的 AgentCue 条目。
    /// <para>
    /// 同时识别两种形态：
    /// <list type="bullet">
    ///   <item>旧版扁平条目（Cursor 形态、以及 Claude 的历史残留）：整条即 AgentCue 的命令，直接移除。</item>
    ///   <item>新版嵌套分组：只摘内层 <c>hooks[]</c> 里命中的命令；仍有用户自有 hook 时整组保留，
    ///         内层被摘空则把外层分组对象一并移除，不留空壳。</item>
    /// </list>
    /// 文件其它字段原样保留。
    /// </para>
    /// </summary>
    internal static bool PruneStopArray(JsonObject root)
    {
        if (root["hooks"] is not JsonObject hooks)
        {
            return false;
        }

        var removedAny = false;
        foreach (var key in new[]
                 {
                     "stop",
                     "Stop",
                     "Notification",
                     "notification",
                     UserPromptSubmitKey,
                     StopFailureKey,
                     PreToolUseKey,
                     PostToolUseKey,
                     BeforeSubmitPromptKey,
                     CursorPreToolUseKey,
                     CursorPostToolUseKey
                 })
        {
            if (hooks[key] is not JsonArray array)
            {
                continue;
            }

            // 倒序删除，避免索引位移。
            for (var i = array.Count - 1; i >= 0; i--)
            {
                if (array[i] is not JsonObject entry || !StripAgentCueFromEntry(entry))
                {
                    continue;
                }

                removedAny = true;

                // 整条 / 分组已无 AgentCue 内容：移除该元素，避免残留空壳对象。
                // 事件键本身保留为空数组，和既有卸载契约一致。
                if (IsEntryEmpty(entry))
                {
                    array.RemoveAt(i);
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

        WriteTempThenMove(path, content);
    }

    /// <summary>
    /// 先写同目录临时文件再原子替换。<c>File.Move</c> 失败（目标只读 / 被占用）时
    /// 在 <c>finally</c> 里静默删除残留的 <c>.tmp</c>，绝不给用户目录留下垃圾文件。
    /// </summary>
    private static void WriteTempThenMove(string path, string content)
    {
        var temp = path + ".tmp";
        var moved = false;
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                TryDeleteQuietly(temp);
            }
        }
    }

    /// <summary>尽最大努力删除文件：任何异常都吞掉，清理失败不能影响主流程。</summary>
    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理是"尽力而为"，失败也不改变调用方的结果。
        }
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
            try
            {
                File.Copy(path, path + BackupSuffix, overwrite: true);
            }
            catch (Exception)
            {
                // 备份失败不阻断写入：与 WriteTextAtomically 保持一致。
            }
        }

        WriteTempThenMove(path, root.ToJsonString(WriteOptions));
    }

    /// <summary>
    /// Antigravity 官方钩子：仅当本机已经有 Gemini / Antigravity 配置目录时才写入。
    /// <c>PreInvocation</c> 上报 running，<c>Stop</c> 上报 completed。内容不变时不落盘。
    /// </summary>
    private bool TryIntegrateAntigravity()
    {
        if (!IsAntigravityInstalled())
        {
            return false;
        }

        var path = AntigravityHooksPath;
        var running = BuildAntigravityRunningCommand();
        var completed = BuildAntigravityCompletedCommand();
        var existed = File.Exists(path);
        JsonObject root;
        if (!existed)
        {
            root = new JsonObject();
        }
        else
        {
            var parsed = ParseJsonObject(path);
            if (parsed is null)
            {
                _log("antigravity hooks.json 解析失败，已跳过写入");
                return false;
            }

            root = parsed;
        }

        if (root[AntigravityHookName] is not null && root[AntigravityHookName] is not JsonObject)
        {
            _log("antigravity agentcue 节点不是对象，已中止写入");
            return false;
        }

        var created = root[AntigravityHookName] is not JsonObject;
        var hook = root[AntigravityHookName] as JsonObject ?? new JsonObject();
        if (!TryEnsureDirectCommand(hook, "PreInvocation", running, out var runningChanged))
        {
            return false;
        }

        if (!TryEnsureDirectCommand(hook, "Stop", completed, out var stopChanged))
        {
            return false;
        }

        if (created)
        {
            root[AntigravityHookName] = hook;
        }

        if (!created && !runningChanged && !stopChanged && existed)
        {
            return true;
        }

        WriteJson(path, root, existed);
        return true;
    }

    /// <summary>
    /// 在 Antigravity 的事件数组里幂等放上一条 AgentCue 命令。
    /// 用户自己的命令保留；过期的 AgentCue 命令换成当前可执行文件路径。
    /// </summary>
    private bool TryEnsureDirectCommand(JsonObject hook, string eventKey, string command, out bool changed)
    {
        changed = false;
        JsonArray array;
        if (hook[eventKey] is null)
        {
            array = new JsonArray();
            hook[eventKey] = array;
            changed = true;
        }
        else if (hook[eventKey] is JsonArray existing)
        {
            array = existing;
        }
        else
        {
            _log("antigravity " + eventKey + " 不是数组，已中止写入");
            return false;
        }

        var foundDesired = false;
        for (var i = array.Count - 1; i >= 0; i--)
        {
            if (array[i] is not JsonObject entry)
            {
                continue;
            }

            var current = TryReadCommand(entry);
            if (!IsAgentCueCommand(current))
            {
                continue;
            }

            if (!foundDesired && string.Equals(current, command, StringComparison.Ordinal))
            {
                foundDesired = true;
                continue;
            }

            array.RemoveAt(i);
            changed = true;
        }

        if (!foundDesired)
        {
            array.Add(new JsonObject
            {
                ["type"] = CommandHookType,
                ["command"] = command
            });
            changed = true;
        }

        return true;
    }

    private bool IsAntigravityInstalled()
    {
        return Directory.Exists(Path.Combine(_userProfile, ".gemini"))
            || Directory.Exists(Path.Combine(_userProfile, ".antigravity"))
            || Directory.Exists(Path.Combine(_userProfile, "AppData", "Roaming", "Antigravity"));
    }

    /// <summary>只摘掉 AgentCue 自己的 Antigravity 钩子，其它钩子名称原样保留。</summary>
    private bool RemoveAntigravityHooks()
    {
        var path = AntigravityHooksPath;
        if (!File.Exists(path))
        {
            return false;
        }

        var root = ParseJsonObject(path);
        if (root is null)
        {
            _log("antigravity hooks.json 解析失败，已跳过清理");
            return false;
        }

        if (root[AntigravityHookName] is not JsonObject hook)
        {
            return false;
        }

        var removed = false;
        foreach (var key in new[] { "PreInvocation", "Stop" })
        {
            if (hook[key] is not JsonArray array)
            {
                continue;
            }

            for (var i = array.Count - 1; i >= 0; i--)
            {
                if (array[i] is not JsonObject entry)
                {
                    continue;
                }

                var command = TryReadCommand(entry);
                if (!IsAgentCueCommand(command))
                {
                    continue;
                }

                array.RemoveAt(i);
                removed = true;
            }

            if (array.Count == 0)
            {
                hook.Remove(key);
            }
        }

        if (!removed)
        {
            return false;
        }

        if (hook.Count == 0)
        {
            root.Remove(AntigravityHookName);
        }

        WriteJson(path, root, backup: true);
        return true;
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

        // 同样走"临时文件 + finally 清理"：失败的写入不会在用户 .codex 目录留下 .tmp。
        WriteTempThenMove(path, builder.ToString());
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
