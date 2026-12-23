using System.IO;
using System.Reflection;
using System.Resources;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Baml2006;
using AgentCue.Collectors.Hooks;
using AgentCue.Collectors.Http;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Config;
using AgentCue.Core.Engine;
using AgentCue.Core.Models;
using AgentCue.Core.Services;
using AgentCue.Routers;

namespace AgentCue.App.Services;

/// <summary>
/// <c>--smoke-check</c>：无窗体、不写用户目录，确认混淆后核心类型、JSON 字段名、双语键和 XAML 资源仍可用。
/// </summary>
public static class SmokeCheckCommand
{
    public const string Flag = "--smoke-check";

    private const int AttachParentProcess = -1;

    private static readonly string[] CoreKeys =
    [
        "Island.Header",
        "State.Running",
        "State.Completed",
        "State.ActionRequired",
        "Tray.Exit",
        "Tray.Feedback",
        "Tray.TrialActive",
        "Feedback.Submit",
        "Crash.Copy",
        "Trial.ExpiredTitle",
        "Onboarding.WelcomeTitle",
        "ExtGuide.WindowTitle",
        "ExtGuide.Step3",
        "Tray.BrowserExtensionGuide"
    ];

    public static bool IsInvocation(IReadOnlyList<string> args)
    {
        return args.Any(arg => arg.Equals(Flag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>供单元测试调用的纯逻辑检查。不加载 XAML，不访问用户目录。</summary>
    public static IReadOnlyList<string> CheckCore()
    {
        var errors = new List<string>();
        CheckAssemblies(errors);
        CheckQueue(errors);
        CheckJson(errors);
        CheckSanitizer(errors);
        CheckUpdate(errors);
        CheckTrial(errors);
        CheckLocalization(errors);
        return errors;
    }

    public static int Run()
    {
        try
        {
            AttachConsole(AttachParentProcess);
        }
        catch (Exception)
        {
            // 没有父控制台时仍然用退出码表达结果。
        }

        var errors = new List<string>();
        try
        {
            errors.AddRange(CheckCore());
        }
        catch (Exception ex)
        {
            errors.Add("core: " + ex.GetType().Name + ": " + ex.Message);
        }

        try
        {
            CheckXaml(errors);
        }
        catch (Exception ex)
        {
            errors.Add("xaml: " + ex.GetType().Name + ": " + ex.Message);
        }

        var logPath = Path.Combine(AppContext.BaseDirectory, "smoke-check.log");
        try
        {
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
            }
        }
        catch (Exception)
        {
            // 日志删不掉不影响退出码。
        }

        if (errors.Count == 0)
        {
            Console.Error.WriteLine("smoke-check ok");
            return 0;
        }

        try
        {
            File.WriteAllLines(logPath, errors);
        }
        catch (Exception)
        {
            // 仍然把错误写到标准错误流。
        }

        foreach (var error in errors)
        {
            Console.Error.WriteLine(error);
        }

        return 1;
    }

    private static void CheckAssemblies(List<string> errors)
    {
        Touch(typeof(RulesConfig).Assembly, "AgentCue.Core", errors);
        Touch(typeof(TaskRouter).Assembly, "AgentCue.Routers", errors);
        Touch(typeof(AgentHookIntegrator).Assembly, "AgentCue.Collectors", errors);
    }

    private static void Touch(Assembly assembly, string expectedName, List<string> errors)
    {
        if (!string.Equals(assembly.GetName().Name, expectedName, StringComparison.Ordinal))
        {
            errors.Add("assembly name " + assembly.GetName().Name);
        }

        try
        {
            _ = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            var loaders = ex.LoaderExceptions ?? Array.Empty<Exception?>();
            var reported = 0;
            foreach (var inner in loaders)
            {
                if (inner is null)
                {
                    continue;
                }

                errors.Add(expectedName + " type load: " + inner.GetType().Name + ": " + inner.Message);
                reported++;
            }

            if (reported == 0)
            {
                errors.Add(expectedName + " type load failed");
            }
        }
    }

    private static void CheckQueue(List<string> errors)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var engine = new TaskQueueEngine(new MemoryQueueStore(), TimeSpan.FromSeconds(3), () => now);
        engine.InitializeAsync().GetAwaiter().GetResult();
        engine.EnqueueEventAsync(Event("1", "claude", "ctx", AgentTaskKind.Running, AgentTaskState.Running, now)).GetAwaiter().GetResult();
        var running = engine.GetSnapshot();
        if (running.Count != 1 || !running[0].IsRunning)
        {
            errors.Add("running enqueue");
        }

        engine.EnqueueEventAsync(Event("2", "claude", "ctx", AgentTaskKind.Completed, AgentTaskState.Completed, now)).GetAwaiter().GetResult();
        var flipped = engine.GetSnapshot();
        if (flipped.Count != 1 || flipped[0].IsRunning || flipped[0].IsActionRequired)
        {
            errors.Add("running flip");
        }

        engine.EnqueueEventAsync(Event("3", "cursor", "other", AgentTaskKind.ActionRequired, AgentTaskState.Completed, now)).GetAwaiter().GetResult();
        if (!engine.GetSnapshot().Any(item => item.IsActionRequired))
        {
            errors.Add("action-required enqueue");
        }
    }

    private static AgentTaskEvent Event(
        string id,
        string source,
        string context,
        string kind,
        AgentTaskState state,
        DateTimeOffset timestamp)
    {
        return new AgentTaskEvent(id, source, context, "title", null, state, timestamp, "terminal", new Dictionary<string, string>(), kind);
    }

    private static void CheckJson(List<string> errors)
    {
        var rules = RulesConfig.CreateDefault();
        rules.FeedbackEndpoint = "https://example.test/api/v1/feedback";
        rules.UpdateManifestUrl = "https://example.test/latest.json";
        rules.CheckUpdatesOnStartup = false;
        var rulesJson = JsonSerializer.Serialize(rules);
        using (var document = JsonDocument.Parse(rulesJson))
        {
            foreach (var name in new[]
                     {
                         "HttpPort", "AuthToken", "SchemaVersion", "OnboardingCompleted",
                         "FeedbackEndpoint", "UpdateManifestUrl", "CheckUpdatesOnStartup"
                     })
            {
                if (!document.RootElement.TryGetProperty(name, out _))
                {
                    errors.Add("rules field " + name);
                }
            }
        }

        var restored = JsonSerializer.Deserialize<RulesConfig>(rulesJson);
        if (restored is null
            || restored.SchemaVersion != 1
            || restored.FeedbackEndpoint != rules.FeedbackEndpoint
            || restored.CheckUpdatesOnStartup)
        {
            errors.Add("rules roundtrip");
        }

        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var evt = Event("evt", "claude", "ctx", AgentTaskKind.Running, AgentTaskState.Running, now);
        var evtJson = JsonSerializer.Serialize(evt);
        using var evtDocument = JsonDocument.Parse(evtJson);
        foreach (var name in new[] { "EventId", "SourceId", "ContextKey", "Title", "State", "Timestamp", "RouteType", "RoutePayload", "Kind" })
        {
            if (!evtDocument.RootElement.TryGetProperty(name, out _))
            {
                errors.Add("event field " + name);
            }
        }

        var evtRestored = JsonSerializer.Deserialize<AgentTaskEvent>(evtJson);
        if (evtRestored is null || evtRestored.Kind != AgentTaskKind.Running || evtRestored.EventId != "evt")
        {
            errors.Add("event roundtrip");
        }

        CheckWindowPlacementRoundtrip(rulesJson, errors);
        CheckTitleFallbackMarker(errors);

        var manifest = new UpdateManifest
        {
            Version = "0.1.0",
            MinRequiredVersion = "0.0.1",
            ChangelogZh = "日志",
            ChangelogEn = "notes",
            DownloadUrl = "https://example.test/AgentCue-Setup.exe",
            Sha256 = "abc"
        };
        var manifestJson = JsonSerializer.Serialize(manifest);
        using (var manifestDocument = JsonDocument.Parse(manifestJson))
        {
            foreach (var name in new[] { "version", "minRequiredVersion", "changelogZh", "changelogEn", "downloadUrl", "sha256" })
            {
                if (!manifestDocument.RootElement.TryGetProperty(name, out _))
                {
                    errors.Add("manifest field " + name);
                }
            }
        }

        var manifestRestored = JsonSerializer.Deserialize<UpdateManifest>(manifestJson);
        if (manifestRestored is null
            || manifestRestored.Version != manifest.Version
            || manifestRestored.MinRequiredVersion != manifest.MinRequiredVersion
            || manifestRestored.ChangelogZh != manifest.ChangelogZh
            || manifestRestored.ChangelogEn != manifest.ChangelogEn
            || manifestRestored.DownloadUrl != manifest.DownloadUrl
            || manifestRestored.Sha256 != manifest.Sha256)
        {
            errors.Add("manifest roundtrip");
        }

        var record = new TrialRecord
        {
            FirstRunUtc = now,
            LastSeenUtc = now,
            Tampered = false,
            LastNoticeDate = "2026-01-01"
        };
        var recordJson = JsonSerializer.Serialize(record);
        using (var recordDocument = JsonDocument.Parse(recordJson))
        {
            foreach (var name in new[] { "FirstRunUtc", "LastSeenUtc", "Tampered", "LastNoticeDate" })
            {
                if (!recordDocument.RootElement.TryGetProperty(name, out _))
                {
                    errors.Add("trial field " + name);
                }
            }
        }

        var recordRestored = JsonSerializer.Deserialize<TrialRecord>(recordJson);
        if (recordRestored is null
            || recordRestored.FirstRunUtc != record.FirstRunUtc
            || recordRestored.LastSeenUtc != record.LastSeenUtc
            || recordRestored.Tampered
            || recordRestored.LastNoticeDate != record.LastNoticeDate)
        {
            errors.Add("trial record roundtrip");
        }

        CheckIncomingEvent(errors);
    }

    /// <summary>
    /// 自定义坐标非空时必须往返；默认 null 不能把 WindowLeft / WindowTop 写进 JSON。
    /// </summary>
    internal static void CheckWindowPlacementRoundtrip(string? defaultRulesJson, List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (string.IsNullOrWhiteSpace(defaultRulesJson))
        {
            errors.Add("window placement omitted");
            return;
        }

        using (var defaultDocument = JsonDocument.Parse(defaultRulesJson))
        {
            if (defaultDocument.RootElement.TryGetProperty("WindowLeft", out _)
                || defaultDocument.RootElement.TryGetProperty("WindowTop", out _))
            {
                errors.Add("window placement omitted");
            }
        }

        var placed = new RulesConfig
        {
            HttpPort = 1,
            AuthToken = "placement-token",
            WindowLeft = 12.5,
            WindowTop = -8.25
        };
        var placedJson = JsonSerializer.Serialize(placed);
        using (var placedDocument = JsonDocument.Parse(placedJson))
        {
            if (!placedDocument.RootElement.TryGetProperty("WindowLeft", out var left)
                || left.ValueKind != JsonValueKind.Number
                || Math.Abs(left.GetDouble() - 12.5) > 0.0001
                || !placedDocument.RootElement.TryGetProperty("WindowTop", out var top)
                || top.ValueKind != JsonValueKind.Number
                || Math.Abs(top.GetDouble() - (-8.25)) > 0.0001)
            {
                errors.Add("window placement serialized");
            }
        }

        var restored = JsonSerializer.Deserialize<RulesConfig>(placedJson);
        if (restored is null
            || restored.WindowLeft is not double leftValue
            || restored.WindowTop is not double topValue
            || Math.Abs(leftValue - 12.5) > 0.0001
            || Math.Abs(topValue - (-8.25)) > 0.0001)
        {
            errors.Add("window placement roundtrip");
        }
    }

    /// <summary>
    /// 兜底标题标记只允许出现在 RoutePayload.titleFallback，不能泄漏成事件顶层属性。
    /// </summary>
    internal static void CheckTitleFallbackMarker(List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var marked = new AgentTaskEvent(
            "evt-fallback",
            "cursor",
            "ctx",
            "任务执行中",
            null,
            AgentTaskState.Running,
            now,
            "workspace",
            new Dictionary<string, string> { [AgentTaskEvent.TitleFallbackKey] = AgentTaskKind.Running },
            AgentTaskKind.Running);
        var markedJson = JsonSerializer.Serialize(marked);
        using var markedDocument = JsonDocument.Parse(markedJson);
        if (markedDocument.RootElement.TryGetProperty("titleFallback", out _)
            || markedDocument.RootElement.TryGetProperty("TitleFallback", out _)
            || markedDocument.RootElement.TryGetProperty("FallbackTitleKind", out _))
        {
            errors.Add("titleFallback leaked");
        }

        if (!markedDocument.RootElement.TryGetProperty("RoutePayload", out var payload)
            || payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty(AgentTaskEvent.TitleFallbackKey, out var marker)
            || marker.GetString() != AgentTaskKind.Running)
        {
            errors.Add("titleFallback payload");
        }
    }

    private static void CheckIncomingEvent(List<string> errors)
    {
        var type = typeof(HttpHookCollector).GetNestedType("IncomingEvent", BindingFlags.NonPublic);
        if (type is null)
        {
            errors.Add("incoming event type");
            return;
        }

        var instance = Activator.CreateInstance(type);
        type.GetProperty("EventId")?.SetValue(instance, "evt-1");
        type.GetProperty("SourceId")?.SetValue(instance, "claude");
        type.GetProperty("Kind")?.SetValue(instance, "running");
        var json = JsonSerializer.Serialize(instance);
        using var document = JsonDocument.Parse(json);
        foreach (var name in new[] { "EventId", "SourceId", "Kind" })
        {
            if (!document.RootElement.TryGetProperty(name, out _))
            {
                errors.Add("incoming field " + name);
            }
        }

        var restored = JsonSerializer.Deserialize(json, type);
        var id = type.GetProperty("EventId")?.GetValue(restored) as string;
        var kind = type.GetProperty("Kind")?.GetValue(restored) as string;
        if (id != "evt-1" || kind != "running")
        {
            errors.Add("incoming roundtrip");
        }
    }

    private static void CheckSanitizer(List<string> errors)
    {
        var sanitized = FeedbackSanitizer.Sanitize(
            @"C:\Users\John Doe\work user.name@domain.com https://user:pass@host/path");
        if (!sanitized.Contains(@"C:\Users\<USER>\work", StringComparison.Ordinal)
            || sanitized.Contains("John", StringComparison.Ordinal)
            || sanitized.Contains("Doe", StringComparison.Ordinal)
            || sanitized.Contains("user.name@domain.com", StringComparison.Ordinal)
            || !sanitized.Contains("<EMAIL>", StringComparison.Ordinal)
            || sanitized.Contains("user:pass@", StringComparison.Ordinal)
            || !sanitized.Contains("https://<REDACTED>@host/path", StringComparison.Ordinal))
        {
            errors.Add("sanitizer");
        }

        var query = FeedbackSanitizer.Sanitize(
            "https://api.example.com/v1/run?tab=logs&api_key=sk_test_123");
        if (query.Contains("sk_test_123", StringComparison.Ordinal)
            || !query.Contains("tab=logs", StringComparison.Ordinal)
            || !query.Contains("api_key=<REDACTED>", StringComparison.Ordinal))
        {
            errors.Add("sanitizer query");
        }
    }

    private static void CheckUpdate(List<string> errors)
    {
        if (!UpdateCheckService.IsNewerVersion("0.0.1", "0.1.0")
            || !UpdateCheckService.IsNewerVersion("0.1.0", "1.0.0")
            || UpdateCheckService.IsNewerVersion("1.0.0", "0.1.0"))
        {
            errors.Add("semver");
        }

        var payload = Encoding.UTF8.GetBytes("agentcue-smoke");
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        using var stream = new MemoryStream(payload);
        if (!UpdateCheckService.VerifySha256(stream, digest))
        {
            errors.Add("sha256");
        }

        var tampered = payload.ToArray();
        tampered[0] ^= 0xFF;
        using var bad = new MemoryStream(tampered);
        if (UpdateCheckService.VerifySha256(bad, digest))
        {
            errors.Add("sha256 tamper");
        }
    }

    private static void CheckTrial(List<string> errors)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "smoke-trial-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var service = new TrialService(dir, () => clock, new SmokeTrialProtector());
            var state = service.Evaluate();
            if (state.Status != TrialStatus.Active || state.DaysRemaining != 30 || state.Tampered)
            {
                errors.Add("trial evaluate");
            }
        }
        catch (Exception ex)
        {
            errors.Add("trial: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                errors.Add("trial cleanup: " + ex.GetType().Name);
            }
        }
    }

    private static void CheckLocalization(List<string> errors)
    {
        var zh = LocalizationService.KeysFor("zh-CN").ToHashSet(StringComparer.Ordinal);
        var en = LocalizationService.KeysFor("en-US").ToHashSet(StringComparer.Ordinal);
        if (!zh.SetEquals(en))
        {
            errors.Add("localization catalogs diverged");
        }

        foreach (var key in CoreKeys)
        {
            if (!zh.Contains(key) || !en.Contains(key))
            {
                errors.Add("localization key " + key);
            }
        }
    }

    private static void CheckXaml(List<string> errors)
    {
        var assembly = typeof(SmokeCheckCommand).Assembly;
        var resourceName = assembly.GetName().Name + ".g.resources";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            errors.Add("missing " + resourceName);
            return;
        }

        var blobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using (var reader = new ResourceReader(stream))
        {
            foreach (System.Collections.DictionaryEntry entry in reader)
            {
                if (entry.Key is not string key)
                {
                    continue;
                }

                if (entry.Value is Stream source)
                {
                    using var copy = new MemoryStream();
                    source.CopyTo(copy);
                    blobs[key] = copy.ToArray();
                }
                else if (entry.Value is byte[] bytes)
                {
                    blobs[key] = bytes;
                }
            }
        }

        foreach (var name in new[]
                 {
                     "app.baml",
                     "mainwindow.baml",
                     "onboardingwindow.baml",
                     "feedbackwindow.baml",
                     "crashreportwindow.baml",
                     "trialexpiredwindow.baml",
                     // 放在 Views 子目录下的窗口，BAML 键带 views/ 前缀。
                     // setupguidewindow 一直在这个子目录里，此前没被纳入门禁，一并补上。
                     "views/setupguidewindow.baml",
                     "views/browserextensionguidewindow.baml"
                 })
        {
            if (!blobs.TryGetValue(name, out var bytes) || bytes.Length == 0)
            {
                errors.Add("missing xaml " + name);
                continue;
            }

            try
            {
                using var baml = new MemoryStream(bytes, writable: false);
                using var bamlReader = new Baml2006Reader(baml);
                var nodes = 0;
                while (bamlReader.Read())
                {
                    nodes++;
                }

                if (nodes == 0)
                {
                    errors.Add("empty xaml " + name);
                }
            }
            catch (Exception ex)
            {
                errors.Add(name + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    private sealed class SmokeTrialProtector : ITrialProtector
    {
        public byte[] Protect(byte[] plaintext)
        {
            return Transform(plaintext);
        }

        public byte[] Unprotect(byte[] ciphertext)
        {
            return Transform(ciphertext);
        }

        private static byte[] Transform(byte[] data)
        {
            var copy = data.ToArray();
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] ^= 0x5A;
            }

            return copy;
        }
    }

    private sealed class MemoryQueueStore : IQueueStore
    {
        private IReadOnlyList<AgentTaskEvent> _items = Array.Empty<AgentTaskEvent>();

        public Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(_items);
        }

        public Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken cancellationToken)
        {
            _items = items.ToArray();
            return Task.CompletedTask;
        }
    }
}
