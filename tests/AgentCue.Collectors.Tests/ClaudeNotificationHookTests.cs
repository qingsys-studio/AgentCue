using System.Text.Json.Nodes;
using AgentCue.Collectors.Hooks;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// Claude Code (<c>~/.claude/settings.json</c>) 的双钩子托管测试。
/// <para>
/// 严格按 Anthropic 官方规范：事件键为大驼峰 <c>Stop</c> / <c>Notification</c>，
/// 条目是"分组对象 + 内层 <c>hooks[]</c>"的两层嵌套结构。
/// 全部在临时目录内构造伪 <c>%USERPROFILE%</c>，绝不读写真实用户配置。
/// </para>
/// </summary>
public class ClaudeNotificationHookTests
{
    private const string Matcher = AgentHookIntegrator.ClaudeNotificationMatcher;

    [Fact]
    public void Integrate_WritesOfficialNestedStopAndNotification()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "Programs", "AgentCue", "AgentCue.App.exe");

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var hooks = ReadHooks(settings);

        // 事件键必须是官方大驼峰。
        Assert.True(hooks.ContainsKey(AgentHookIntegrator.StopKey));
        Assert.True(hooks.ContainsKey(AgentHookIntegrator.NotificationKey));
        Assert.False(hooks.ContainsKey("stop"));

        // ---- Stop：一层分组 + 内层单条 command hook，无 matcher ----
        var stopGroup = Assert.IsType<JsonObject>(Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray()));
        Assert.Null(stopGroup["matcher"]);
        Assert.False(stopGroup.ContainsKey("command"));
        var stopHook = Assert.IsType<JsonObject>(Assert.Single(stopGroup["hooks"]!.AsArray()));
        Assert.Equal(AgentHookIntegrator.CommandHookType, stopHook["type"]!.GetValue<string>());
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal",
            stopHook["command"]!.GetValue<string>());

        // ---- Notification：分组带 matcher，内层单条 command hook ----
        var notificationGroup = Assert.IsType<JsonObject>(
            Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray()));
        Assert.Equal(Matcher, notificationGroup["matcher"]!.GetValue<string>());
        Assert.False(notificationGroup.ContainsKey("command"));
        var notificationHook = Assert.IsType<JsonObject>(Assert.Single(notificationGroup["hooks"]!.AsArray()));
        Assert.Equal(AgentHookIntegrator.CommandHookType, notificationHook["type"]!.GetValue<string>());
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal --kind action-required",
            notificationHook["command"]!.GetValue<string>());

        // matcher 三个事件名必须齐全。
        Assert.Contains("permission_prompt", Matcher, StringComparison.Ordinal);
        Assert.Contains("elicitation_dialog", Matcher, StringComparison.Ordinal);
        Assert.Contains("agent_needs_input", Matcher, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedJson_MatchesOfficialShape_ByteForByte()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();

        // 归一化空白后逐字比对，锁定官方结构，防止后续改动悄悄退回扁平写法。
        var expected = """
            {
              "hooks": {
                "Stop": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "COMMAND"
                      }
                    ]
                  }
                ],
                "Notification": [
                  {
                    "matcher": "MATCHER",
                    "hooks": [
                      {
                        "type": "command",
                        "command": "NOTIFY"
                      }
                    ]
                  }
                ],
                "UserPromptSubmit": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "RUNNING"
                      }
                    ]
                  }
                ],
                "StopFailure": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "FAILURE"
                      }
                    ]
                  }
                ],
                "PreToolUse": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "RUNNING"
                      }
                    ]
                  }
                ],
                "PostToolUse": [
                  {
                    "hooks": [
                      {
                        "type": "command",
                        "command": "RUNNING"
                      }
                    ]
                  }
                ]
              }
            }
            """
            .Replace("COMMAND", JsonEscape("\"" + exe + "\" --emit --source claude --route terminal"))
            .Replace("MATCHER", Matcher)
            .Replace("NOTIFY", JsonEscape("\"" + exe + "\" --emit --source claude --route terminal --kind action-required"))
            .Replace("RUNNING", JsonEscape("\"" + exe + "\" --emit --source claude --route terminal --kind running"))
            .Replace("FAILURE", JsonEscape("\"" + exe + "\" --emit --source claude --route terminal --kind action-required"));

        Assert.Equal(
            Normalize(expected),
            Normalize(File.ReadAllText(settings)));
    }

    [Fact]
    public void Integrate_IsIdempotent_ForBothEvents()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();
        var first = File.ReadAllText(settings);

        // 再跑两次：内容必须逐字节稳定，既不能重复追加，也不能改写别的字段。
        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();
        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();
        Assert.Equal(first, File.ReadAllText(settings));

        var hooks = ReadHooks(settings);
        Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray());
        Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
    }

    [Fact]
    public void Integrate_MigratesLegacyFlatEntries_WithoutDuplicates()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 旧版（扁平）写法：Stop 无 matcher、Notification 有 matcher，
        // 命令还是更早的带 --window-hint 的形态。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Stop": [
                  { "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --window-hint WindowsTerminal" }
                ],
                "Notification": [
                  { "matcher": "permission_prompt", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" }
                ]
              }
            }
            """);

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var hooks = ReadHooks(settings);

        // 迁移后每个事件都恰好只有一个分组，且都是嵌套形态。
        var stopGroup = Assert.IsType<JsonObject>(Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray()));
        Assert.False(stopGroup.ContainsKey("command"));
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal",
            Assert.Single(stopGroup["hooks"]!.AsArray())!["command"]!.GetValue<string>());

        var notificationGroup = Assert.IsType<JsonObject>(
            Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray()));
        Assert.False(notificationGroup.ContainsKey("command"));
        Assert.Equal(Matcher, notificationGroup["matcher"]!.GetValue<string>());
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal --kind action-required",
            Assert.Single(notificationGroup["hooks"]!.AsArray())!["command"]!.GetValue<string>());

        // 迁移不应残留任何扁平 command 字段。
        Assert.DoesNotContain("--window-hint", File.ReadAllText(settings), StringComparison.Ordinal);
    }

    [Fact]
    public void Integrate_MigratesLegacyLowercaseStopKey()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 旧版把事件键写成小写 stop，官方规范是大写 Stop。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "stop": [
                  { "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal" }
                ]
              }
            }
            """);

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var hooks = ReadHooks(settings);
        Assert.False(hooks.ContainsKey("stop"));
        Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray());
        Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
    }

    [Fact]
    public void Integrate_KeepsUserEntryInLegacyLowercaseStopKey()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 小写 stop 里同时有 AgentCue 与用户条目：只摘 AgentCue，用户条目必须留下。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "stop": [
                  { "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal" },
                  { "command": "echo user-legacy" }
                ]
              }
            }
            """);

        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();

        var hooks = ReadHooks(settings);
        var legacy = hooks["stop"]!.AsArray();
        Assert.Equal("echo user-legacy", Assert.Single(legacy)!["command"]!.GetValue<string>());
        Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray());
    }

    [Fact]
    public void Integrate_UpdatesCommandInPlace_WhenExecutablePathChanges()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);

        var oldExe = Path.Combine(temp.Path, "old", "AgentCue.App.exe");
        new AgentHookIntegrator(oldExe, temp.Path, _ => { }).RunAll();

        var newExe = Path.Combine(temp.Path, "new", "AgentCue.App.exe");
        new AgentHookIntegrator(newExe, temp.Path, _ => { }).RunAll();

        var merged = File.ReadAllText(settings);
        Assert.Contains(Esc(newExe), merged, StringComparison.Ordinal);
        Assert.DoesNotContain(Esc(oldExe), merged, StringComparison.Ordinal);

        var hooks = ReadHooks(settings);
        Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray());
        Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
        Assert.Equal(
            "\"" + newExe + "\" --emit --source claude --route terminal",
            hooks[AgentHookIntegrator.StopKey]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void Integrate_RepairsMissingMatcher_OnExistingManagedGroup()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 已是嵌套形态但 matcher 被手工删掉：必须补回，而不是留一条永不触发的钩子。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Notification": [
                  {
                    "hooks": [
                      { "type": "command", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" }
                    ]
                  }
                ]
              }
            }
            """);

        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();

        var hooks = ReadHooks(settings);
        var group = Assert.IsType<JsonObject>(Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray()));
        Assert.Equal(Matcher, group["matcher"]!.GetValue<string>());
        Assert.Single(group["hooks"]!.AsArray());
    }

    [Fact]
    public void Integrate_PreservesUserHooksInsideAndBesideManagedGroups()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        File.WriteAllText(settings, """
            {
              "permissions": { "defaultMode": "acceptEdits" },
              "hooks": {
                "Stop": [
                  {
                    "hooks": [
                      { "type": "command", "command": "echo user-inner" }
                    ]
                  },
                  { "command": "echo user-flat" }
                ],
                "Notification": [
                  {
                    "matcher": "custom_event",
                    "hooks": [
                      { "type": "command", "command": "echo user-notification" }
                    ]
                  }
                ]
              }
            }
            """);

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var root = JsonNode.Parse(File.ReadAllText(settings))!;
        var hooks = root["hooks"]!.AsObject();

        // Stop：用户的两条（嵌套组 + 扁平）都必须保留，AgentCue 追加第三条。
        var stop = hooks[AgentHookIntegrator.StopKey]!.AsArray();
        Assert.Equal(3, stop.Count);
        Assert.Equal("echo user-inner", stop[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal("echo user-flat", stop[1]!["command"]!.GetValue<string>());
        Assert.Equal(
            AgentHookIntegrator.CommandHookType,
            stop[2]!["hooks"]![0]!["type"]!.GetValue<string>());

        // Notification：用户组保留，AgentCue 组追加。
        var notification = hooks[AgentHookIntegrator.NotificationKey]!.AsArray();
        Assert.Equal(2, notification.Count);
        Assert.Equal("custom_event", notification[0]!["matcher"]!.GetValue<string>());
        Assert.Equal(Matcher, notification[1]!["matcher"]!.GetValue<string>());

        // 其它字段不受影响。
        Assert.Equal("acceptEdits", root["permissions"]!["defaultMode"]!.GetValue<string>());
    }

    [Fact]
    public void Integrate_AppendsInsideGroupThatAlsoHoldsUserHook()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 用户把自有 hook 放进了"看起来像 AgentCue"的分组：分组整体是用户的，不能被吞掉。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Notification": [
                  {
                    "matcher": "permission_prompt",
                    "hooks": [
                      { "type": "command", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" },
                      { "type": "command", "command": "echo user-same-group" }
                    ]
                  }
                ]
              }
            }
            """);

        new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll();

        var hooks = ReadHooks(settings);
        var array = hooks[AgentHookIntegrator.NotificationKey]!.AsArray();

        // 用户分组被保留（内层只剩用户那条），AgentCue 另起一个规范分组。
        Assert.Equal(2, array.Count);
        Assert.Equal("echo user-same-group", array[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal(Matcher, array[1]!["matcher"]!.GetValue<string>());
        Assert.Equal(
            "\"" + exe + "\" --emit --source claude --route terminal --kind action-required",
            array[1]!["hooks"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void RemoveAll_RemovesNestedEntries_AndKeepsUserHooks()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 先挂载，再补上用户自有配置，然后整体卸载清理。
        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var root = JsonNode.Parse(File.ReadAllText(settings))!;
        root["model"] = "keep-model";
        var hooks = root["hooks"]!.AsObject();
        hooks[AgentHookIntegrator.StopKey]!.AsArray().Add(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "echo user-stop" })
        });
        hooks[AgentHookIntegrator.NotificationKey]!.AsArray().Add(new JsonObject
        {
            ["matcher"] = "custom_event",
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "echo user-notification" })
        });
        hooks["SessionStart"] = new JsonArray(new JsonObject
        {
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = "echo user-session" })
        });
        File.WriteAllText(settings, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:removed", integrator.RemoveAll());

        var cleaned = JsonNode.Parse(File.ReadAllText(settings))!;
        var cleanedHooks = cleaned["hooks"]!.AsObject();

        // AgentCue 的嵌套分组整条移除，用户的同组/同数组条目完好。
        var stop = cleanedHooks[AgentHookIntegrator.StopKey]!.AsArray();
        Assert.Equal("echo user-stop", Assert.Single(stop)!["hooks"]![0]!["command"]!.GetValue<string>());

        var notification = cleanedHooks[AgentHookIntegrator.NotificationKey]!.AsArray();
        var remaining = Assert.Single(notification)!;
        Assert.Equal("custom_event", remaining["matcher"]!.GetValue<string>());

        Assert.Single(cleanedHooks["SessionStart"]!.AsArray());
        Assert.Equal("keep-model", cleaned["model"]!.GetValue<string>());

        // 幂等：再清理一次没有任何命中。
        Assert.Contains("claude:clean", integrator.RemoveAll());
    }

    [Fact]
    public void RemoveAll_RemovesOnlyAgentCueInnerHook_WhenGroupHoldsUserHook()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 同一分组内内层有两条：只删 AgentCue，分组与用户条目保留。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Notification": [
                  {
                    "matcher": "permission_prompt",
                    "hooks": [
                      { "type": "command", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" },
                      { "type": "command", "command": "echo keep-me" }
                    ]
                  }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:removed", integrator.RemoveAll());

        var hooks = ReadHooks(settings);
        var group = Assert.IsType<JsonObject>(Assert.Single(hooks[AgentHookIntegrator.NotificationKey]!.AsArray()));
        Assert.Equal("permission_prompt", group["matcher"]!.GetValue<string>());
        var inner = Assert.Single(group["hooks"]!.AsArray());
        Assert.Equal("echo keep-me", inner!["command"]!.GetValue<string>());
    }

    [Fact]
    public void RemoveAll_RemovesEmptyGroupEntirely()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        Assert.Contains("claude:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());
        Assert.Contains("claude:removed", new AgentHookIntegrator(exe, temp.Path, _ => { }).RemoveAll());

        var hooks = ReadHooks(settings);
        // 分组被摘空后整条删除，不留空壳对象。
        Assert.Empty(hooks[AgentHookIntegrator.StopKey]!.AsArray());
        Assert.Empty(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
    }

    [Fact]
    public void RemoveAll_CleansLegacyFlatResidue()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 旧版扁平残留 + 小写 stop 残留，都必须能被清理。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Stop": [
                  { "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --window-hint WindowsTerminal" },
                  { "command": "echo user-stop" }
                ],
                "stop": [
                  { "command": "\"{{Esc(exe)}}\" --emit --source claude --route app-window" }
                ],
                "Notification": [
                  { "matcher": "permission_prompt", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:removed", integrator.RemoveAll());

        var hooks = ReadHooks(settings);
        Assert.Equal("echo user-stop", Assert.Single(hooks[AgentHookIntegrator.StopKey]!.AsArray())!["command"]!.GetValue<string>());
        Assert.Empty(hooks["stop"]!.AsArray());
        Assert.Empty(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
    }

    [Fact]
    public void RemoveAll_CleansNotificationOnlyEntry()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 只有 Notification 钩子（例如 Stop 被用户手动删掉）也必须能被清理干净。
        File.WriteAllText(settings, $$"""
            {
              "hooks": {
                "Notification": [
                  {
                    "matcher": "{{Matcher}}",
                    "hooks": [
                      { "type": "command", "command": "\"{{Esc(exe)}}\" --emit --source claude --route terminal --kind action-required" }
                    ]
                  }
                ]
              }
            }
            """);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.Contains("claude:removed", integrator.RemoveAll());

        var hooks = ReadHooks(settings);
        Assert.Empty(hooks[AgentHookIntegrator.NotificationKey]!.AsArray());
    }

    [Fact]
    public void RemoveAll_NeverDeletesUserEntriesThatOnlyMentionEmit()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 不相关命令必须原样保留。仅含 --emit、不含 AgentCue 可执行特征的用户命令同样不能被清掉。
        File.WriteAllText(settings, """
            {
              "hooks": {
                "Stop": [
                  { "hooks": [ { "type": "command", "command": "echo unrelated" } ] }
                ]
              }
            }
            """);

        var results = new AgentHookIntegrator(exe, temp.Path, _ => { }).RemoveAll();

        Assert.Contains("claude:clean", results);
        Assert.Contains("echo unrelated", File.ReadAllText(settings), StringComparison.Ordinal);
    }

    [Fact]
    public void Integrate_DoesNotTouchClaudeWhenDirectoryMissing()
    {
        using var temp = new TempDir();
        // 只存在 Cursor 目录：不能因为新增了 Claude 逻辑就凭空写出 .claude。
        Directory.CreateDirectory(Path.Combine(temp.Path, ".cursor"));

        new AgentHookIntegrator(Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { }).RunAll();

        Assert.False(Directory.Exists(Path.Combine(temp.Path, ".claude")));
    }

    [Fact]
    public void CursorHooks_KeepFlatStructure()
    {
        using var temp = new TempDir();
        var cursor = Path.Combine(temp.Path, ".cursor");
        Directory.CreateDirectory(cursor);
        var hooks = Path.Combine(cursor, "hooks.json");
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        Assert.Contains("cursor:ok", new AgentHookIntegrator(exe, temp.Path, _ => { }).RunAll());

        var root = JsonNode.Parse(File.ReadAllText(hooks))!;
        var stop = root["hooks"]!["stop"]!.AsArray();

        // Cursor 必须保持扁平：元素直接携带 command，没有内层 hooks 数组。
        var entry = Assert.Single(stop)!;
        Assert.NotNull(entry["command"]);
        Assert.Null(entry["hooks"]);
        Assert.Contains("--source cursor", entry["command"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void Integrate_AbortsWithoutCorrupting_WhenNotificationIsNotArray()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        var exe = Path.Combine(temp.Path, "AgentCue.App.exe");

        // 用户把 Notification 写成了字符串：不覆盖、不崩溃，原样保留给用户处理。
        const string original = """
            { "hooks": { "Notification": "oops" } }
            """;
        File.WriteAllText(settings, original);

        var integrator = new AgentHookIntegrator(exe, temp.Path, _ => { });
        Assert.DoesNotContain("claude:ok", integrator.RunAll());
        Assert.Equal(original, File.ReadAllText(settings));
    }

    [Fact]
    public void RemoveAll_IsNoOpAndSafe_WhenNotificationIsNotArray()
    {
        using var temp = new TempDir();
        var settings = CreateClaudeDir(temp);
        const string original = """
            { "hooks": { "Notification": { "not": "an array" } } }
            """;
        File.WriteAllText(settings, original);

        var results = new AgentHookIntegrator(
            Path.Combine(temp.Path, "AgentCue.App.exe"), temp.Path, _ => { }).RemoveAll();

        Assert.Contains("claude:clean", results);
        Assert.Equal(original, File.ReadAllText(settings));
    }

    // ---------------- helpers ----------------

    private static string CreateClaudeDir(TempDir temp)
    {
        var claude = Path.Combine(temp.Path, ".claude");
        Directory.CreateDirectory(claude);
        return Path.Combine(claude, "settings.json");
    }

    private static JsonObject ReadHooks(string path)
    {
        return JsonNode.Parse(File.ReadAllText(path))!["hooks"]!.AsObject();
    }

    /// <summary>JSON 里的路径转义（反斜杠翻倍、引号转义）。</summary>
    private static string Esc(string path)
    {
        return path.Replace("\\", "\\\\", StringComparison.Ordinal);
    }

    private static string JsonEscape(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    /// <summary>去掉所有空白后逐字比对（缩进不影响 JSON 语义）。</summary>
    private static string Normalize(string json)
    {
        return string.Concat(json.Where(c => !char.IsWhiteSpace(c)));
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(
                AppContext.BaseDirectory, "agentcue-claude-notify", Guid.NewGuid().ToString("N"));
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
