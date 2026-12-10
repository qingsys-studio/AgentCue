using System.Text;
using AgentCue.Core.Diagnostics;

namespace AgentCue.Collectors.Hooks;

/// <summary>
/// OpenCode 自动插件托管。
/// <para>
/// OpenCode 没有 Claude / Codex 那样的单行通知命令，只能通过插件接入，
/// 因此这里生成一个独立的 <c>plugins/agentcue-notify.js</c>：
/// 文件首行带 <c>// Managed by AgentCue</c> 标记，只由本类读写，
/// 绝不触碰用户自己在该目录下的其它插件。
/// </para>
/// <para>
/// 写入是幂等的：内容相同则完全不落盘；<c>.exe</c> 安装路径变化时，
/// 下次启动会自动用新路径重写（自愈）。
/// </para>
/// </summary>
public sealed class OpenCodeHookAdapter
{
    public const string PluginFileName = "agentcue-notify.js";

    /// <summary>文件首行标记，用于识别"这是 AgentCue 生成的文件"。</summary>
    public const string ManagedMarker = "// Managed by AgentCue";

    /// <summary>未检测到 OpenCode 时的结果。</summary>
    public const string NotFoundResult = "opencode:not-found";

    /// <summary>写入成功 / 已是最新时的结果。</summary>
    public const string OkResult = "opencode:ok";

    /// <summary>写入失败时的结果。</summary>
    public const string ErrorResult = "opencode:error";

    private readonly string _executablePath;
    private readonly string _userProfile;
    private readonly string? _xdgConfigHome;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, bool> _fileExists;
    private readonly Action<string> _log;
    private readonly string _permissionTitle;

    public OpenCodeHookAdapter(
        string executablePath,
        string userProfile,
        string? xdgConfigHome = null,
        Func<string, bool>? directoryExists = null,
        Func<string, bool>? fileExists = null,
        Action<string>? log = null,
        string? permissionTitle = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        _executablePath = Path.GetFullPath(executablePath);
        _userProfile = string.IsNullOrWhiteSpace(userProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfile;
        _xdgConfigHome = string.IsNullOrWhiteSpace(xdgConfigHome) ? null : xdgConfigHome;
        _directoryExists = directoryExists ?? Directory.Exists;
        _fileExists = fileExists ?? File.Exists;
        _log = log ?? (_ => { });
        _permissionTitle = string.IsNullOrWhiteSpace(permissionTitle)
            ? "OpenCode 等待确认"
            : permissionTitle;
    }

    /// <summary>OpenCode 配置根目录（<c>XDG_CONFIG_HOME\opencode</c> 或 <c>%USERPROFILE%\.config\opencode</c>）。</summary>
    public string ConfigDirectory => _xdgConfigHome is null
        ? Path.Combine(_userProfile, ".config", "opencode")
        : Path.Combine(_xdgConfigHome, "opencode");

    public string PluginsDirectory => Path.Combine(ConfigDirectory, "plugins");

    public string PluginPath => Path.Combine(PluginsDirectory, PluginFileName);

    /// <summary>OpenCode 的数据目录：只在配置目录缺失时用来判断"OpenCode 确实装了"。</summary>
    public string ShareDirectory => Path.Combine(_userProfile, ".local", "share", "opencode");

    /// <summary>
    /// 执行一次幂等挂载。
    /// <list type="bullet">
    ///   <item>配置目录存在 → 直接写插件。</item>
    ///   <item>配置目录不存在但数据目录存在 → 说明 OpenCode 已安装，创建配置目录后写入。</item>
    ///   <item>两者都不存在 → 返回 <c>opencode:not-found</c>，不做任何写入。</item>
    /// </list>
    /// </summary>
    public string Run()
    {
        try
        {
            if (!_directoryExists(ConfigDirectory))
            {
                if (!_directoryExists(ShareDirectory))
                {
                    _log("opencode not installed, skip");
                    return NotFoundResult;
                }

                _log("opencode data dir found, creating config dir");
            }

            var created = WritePluginIfNeeded();
            _log(created ? "opencode plugin written" : "opencode plugin up to date");
            return OkResult;
        }
        catch (Exception ex)
        {
            _log("opencode plugin failed: " + ex.GetType().Name + ": " + ex.Message);
            return ErrorResult;
        }
    }

    /// <summary>生成插件源码。纯函数，便于测试对比内容。</summary>
    public string BuildPluginSource()
    {
        var executable = JsString(_executablePath);
        var title = JsString(_permissionTitle);

        var builder = new StringBuilder();
        builder.Append(ManagedMarker).Append('\n');
        builder.Append("// Auto-generated for OpenCode. AgentCue rewrites this file on every start;\n");
        builder.Append("// put your own automation in a separate plugin file instead of editing this one.\n");
        builder.Append("import { spawn } from \"node:child_process\";\n");
        builder.Append('\n');
        builder.Append("const AGENTCUE_EXECUTABLE = ").Append(executable).Append(";\n");
        builder.Append("const PERMISSION_TITLE = ").Append(title).Append(";\n");
        builder.Append('\n');
        builder.Append("/**\n");
        builder.Append(" * Fire-and-forget notification. Detached + ignored stdio so OpenCode never waits\n");
        builder.Append(" * on AgentCue and no console window flashes on Windows.\n");
        builder.Append(" */\n");
        builder.Append("function notifyAgentCue(workspace, extraArgs) {\n");
        builder.Append("  try {\n");
        builder.Append("    const args = [\"--emit\", \"--source\", \"opencode\", \"--route\", \"terminal\"];\n");
        builder.Append("    if (workspace && workspace.length > 0) {\n");
        builder.Append("      args.push(\"--workspace\", workspace);\n");
        builder.Append("    }\n");
        builder.Append("    if (Array.isArray(extraArgs)) {\n");
        builder.Append("      args.push(...extraArgs);\n");
        builder.Append("    }\n");
        builder.Append("    const child = spawn(AGENTCUE_EXECUTABLE, args, {\n");
        builder.Append("      detached: true,\n");
        builder.Append("      stdio: \"ignore\",\n");
        builder.Append("      windowsHide: true,\n");
        builder.Append("    });\n");
        builder.Append("    // spawn 的 ENOENT/EPERM 是异步 error 事件，同步 try/catch 抓不到。\n");
        builder.Append("    // 必须显式挂监听器，否则 exe 被移动/卸载后会让 OpenCode 自身崩溃。\n");
        builder.Append("    if (child && typeof child.on === \"function\") {\n");
        builder.Append("      child.on(\"error\", () => {});\n");
        builder.Append("    }\n");
        builder.Append("    if (child && typeof child.unref === \"function\") {\n");
        builder.Append("      child.unref();\n");
        builder.Append("    }\n");
        builder.Append("  } catch {\n");
        builder.Append("    // Notification is best-effort: never break the OpenCode session.\n");
        builder.Append("  }\n");
        builder.Append("}\n");
        builder.Append('\n');
        builder.Append("const COMPLETION_EVENTS = new Set([\n");
        builder.Append("  \"session.idle\",\n");
        builder.Append("  \"session.execution.succeeded\",\n");
        builder.Append("]);\n");
        builder.Append('\n');
        builder.Append("function isSessionBusy(props) {\n");
        builder.Append("  const event = props && props.event;\n");
        builder.Append("  if (!event || typeof event !== \"object\") {\n");
        builder.Append("    return false;\n");
        builder.Append("  }\n");
        builder.Append("  if (event.status === \"busy\") {\n");
        builder.Append("    return true;\n");
        builder.Append("  }\n");
        builder.Append("  const properties = event.properties;\n");
        builder.Append("  if (properties && typeof properties === \"object\" && properties.status === \"busy\") {\n");
        builder.Append("    return true;\n");
        builder.Append("  }\n");
        builder.Append("  return false;\n");
        builder.Append("}\n");
        builder.Append('\n');
        builder.Append("function resolveWorkspace(ctx, props) {\n");
        builder.Append("  const candidates = [\n");
        builder.Append("    props && props.directory,\n");
        builder.Append("    ctx && ctx.directory,\n");
        builder.Append("    props && props.worktree,\n");
        builder.Append("    ctx && ctx.worktree,\n");
        builder.Append("    props && props.project && props.project.path,\n");
        builder.Append("    props && props.info && props.info.directory,\n");
        builder.Append("    process.cwd(),\n");
        builder.Append("  ];\n");
        builder.Append("  for (const value of candidates) {\n");
        builder.Append("    if (typeof value === \"string\" && value.length > 0) {\n");
        builder.Append("      return value;\n");
        builder.Append("    }\n");
        builder.Append("  }\n");
        builder.Append("  return \"\";\n");
        builder.Append("}\n");
        builder.Append('\n');
        builder.Append("export const AgentCueNotify = async (ctx) => {\n");
        builder.Append("  return {\n");
        builder.Append("    event: async (props) => {\n");
        builder.Append("      try {\n");
        builder.Append("        const name = props && props.event && props.event.type;\n");
        builder.Append("        if (typeof name !== \"string\") {\n");
        builder.Append("          return;\n");
        builder.Append("        }\n");
        builder.Append('\n');
        builder.Append("        const workspace = resolveWorkspace(ctx, props);\n");
        builder.Append("        if (name === \"permission.asked\") {\n");
        builder.Append("          // 等待用户批准：不是完成，而是催办，必须带上 action-required 语义。\n");
        builder.Append("          notifyAgentCue(workspace, [\"--title\", PERMISSION_TITLE, \"--kind\", \"action-required\"]);\n");
        builder.Append("          return;\n");
        builder.Append("        }\n");
        builder.Append('\n');
        builder.Append("        // session.busy，以及 session.status 里状态为 busy 的分支，都表示仍在执行。\n");
        builder.Append("        if (name === \"session.busy\" || (name === \"session.status\" && isSessionBusy(props))) {\n");
        builder.Append("          notifyAgentCue(workspace, [\"--kind\", \"running\"]);\n");
        builder.Append("          return;\n");
        builder.Append("        }\n");
        builder.Append('\n');
        builder.Append("        if (COMPLETION_EVENTS.has(name)) {\n");
        builder.Append("          notifyAgentCue(workspace, null);\n");
        builder.Append("        }\n");
        builder.Append("      } catch {\n");
        builder.Append("        // Swallow everything: a broken notifier must never surface in OpenCode.\n");
        builder.Append("      }\n");
        builder.Append("    },\n");
        builder.Append("  };\n");
        builder.Append("};\n");
        return builder.ToString();
    }

    /// <summary>
    /// 卸载清理：仅当插件文件存在**且**首行带 <see cref="ManagedMarker"/> 时删除它。
    /// 用户自己写的插件绝不会被碰到（文件名不同、且没有我们的标记）。
    /// </summary>
    /// <returns>确实删除了 AgentCue 生成的插件时返回 <c>true</c>。</returns>
    public bool RemoveAll()
    {
        try
        {
            if (!_fileExists(PluginPath))
            {
                _log("opencode plugin not present, nothing to remove");
                return false;
            }

            string content;
            try
            {
                content = File.ReadAllText(PluginPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                _log("opencode plugin unreadable, skip removal: " + ex.GetType().Name);
                return false;
            }

            // 双保险：文件名匹配 + 首行标记匹配。任一不符都视为"用户自有文件"，绝不删除。
            if (!IsManagedFile(content))
            {
                _log("opencode plugin is not managed by AgentCue, keep it");
                return false;
            }

            File.Delete(PluginPath);
            _log("opencode plugin removed");
            return true;
        }
        catch (Exception ex)
        {
            _log("opencode plugin removal failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>内容不同才写；返回是否真的写了盘。</summary>
    private bool WritePluginIfNeeded()
    {
        var source = BuildPluginSource();

        if (_fileExists(PluginPath))
        {
            try
            {
                if (string.Equals(File.ReadAllText(PluginPath, Encoding.UTF8), source, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch (Exception)
            {
                // 读不出来（被占用/权限）时按"需要重写"处理。
            }
        }

        Directory.CreateDirectory(PluginsDirectory);

        // 先写临时文件再原子替换，避免 OpenCode 在写入过程中读到半个文件。
        var temp = PluginPath + ".tmp";
        File.WriteAllText(temp, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, PluginPath, overwrite: true);
        return true;
    }

    /// <summary>
    /// 转成 JS 字符串字面量。Windows 路径含反斜杠，必须转义，
    /// 否则 <c>C:\Program</c> 里的 <c>\P</c> 会破坏语句。
    /// </summary>
    internal static string JsString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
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
                    builder.Append(ch);
                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>文件是否由 AgentCue 生成（首行标记）。用于"绝不覆盖用户自有插件"的防线。</summary>
    public static bool IsManagedFile(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return false;
        }

        var firstLine = content.Split('\n', 2)[0].TrimEnd('\r');
        return firstLine.Trim().Equals(ManagedMarker, StringComparison.Ordinal);
    }
}
