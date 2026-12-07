using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;
using AgentCue.Core.Storage;

namespace AgentCue.Core.Tests;

/// <summary>
/// <see cref="AppPaths"/> 的纯逻辑路径解析测试。
/// 全部使用临时目录，绝不触碰真实的 LocalAppData。
/// </summary>
public class AppPathsTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _exeDirectory;
    private readonly string _localAppData;

    public AppPathsTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), "agentcue-apppaths-" + Guid.NewGuid().ToString("N"));
        _exeDirectory = Path.Combine(_sandbox, "Programs", "AgentCue");
        _localAppData = Path.Combine(_sandbox, "LocalAppData");
        Directory.CreateDirectory(_exeDirectory);
        Directory.CreateDirectory(_localAppData);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
            {
                Directory.Delete(_sandbox, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void DefaultMode_RootIsLocalAppDataAgentCue()
    {
        var paths = AppPaths.Resolve(_exeDirectory, _localAppData);

        Assert.False(paths.IsPortable);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue"), paths.RootDirectory);
        Assert.Equal(_exeDirectory, paths.ExecutableDirectory);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue", "config"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue", "config", "rules.json"), paths.RulesFilePath);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue", "data"), paths.DataDirectory);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue", "data", "queue.snapshot.json"), paths.QueueSnapshotPath);
        Assert.Equal(Path.Combine(_localAppData, "AgentCue", "data", "diagnostics.log"), paths.DiagnosticsLogPath);
    }

    [Fact]
    public void PortableFlag_FallsBackToExecutableDirectory()
    {
        File.WriteAllText(Path.Combine(_exeDirectory, "portable.flag"), string.Empty);

        var paths = AppPaths.Resolve(_exeDirectory, _localAppData);

        Assert.True(paths.IsPortable);
        Assert.Equal(_exeDirectory, paths.RootDirectory);
        Assert.Equal(Path.Combine(_exeDirectory, "config", "rules.json"), paths.RulesFilePath);
        Assert.Equal(Path.Combine(_exeDirectory, "data", "queue.snapshot.json"), paths.QueueSnapshotPath);
        // 便携模式绝不在 LocalAppData 下留任何痕迹。
        Assert.DoesNotContain("LocalAppData", paths.RootDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PortableFlag_OnlyCountsInExecutableDirectory()
    {
        // 标记文件放在 LocalAppData 里不应生效，只认 exe 同级目录。
        Directory.CreateDirectory(Path.Combine(_localAppData, "AgentCue"));
        File.WriteAllText(Path.Combine(_localAppData, "AgentCue", "portable.flag"), string.Empty);

        var paths = AppPaths.Resolve(_exeDirectory, _localAppData);

        Assert.False(paths.IsPortable);
    }

    [Fact]
    public void Resolve_IsDeterministic_SoMainProcessAndEmitAgree()
    {
        // 同一 (exe 目录, LocalAppData) 输入必须解析出完全相同的路径集合：
        // 这是主进程与 --emit 子命令共用同一份 rules.json 的前提。
        var first = AppPaths.Resolve(_exeDirectory, _localAppData);
        var second = AppPaths.Resolve(_exeDirectory, _localAppData);

        Assert.Equal(first.RootDirectory, second.RootDirectory);
        Assert.Equal(first.RulesFilePath, second.RulesFilePath);
        Assert.Equal(first.QueueSnapshotPath, second.QueueSnapshotPath);
        Assert.Equal(first.DiagnosticsLogPath, second.DiagnosticsLogPath);
    }

    [Fact]
    public void Current_IsSharedByAllConsumers()
    {
        // 主进程侧各组件默认路径必须同源，不能各自拼 "config"/"data" 相对路径。
        var current = AppPaths.Current;

        Assert.Equal(current.RulesFilePath, ConfigLoader.ResolveDefaultPath());
        Assert.Equal(current.QueueSnapshotPath, new JsonFileQueueStore().FilePath);
        Assert.Equal(current.DiagnosticsLogPath, DiagnosticLog.ResolvePath());
    }

    [Fact]
    public void TryMigrateLegacyRules_CopiesLegacyConfigIntoDefaultRoot()
    {
        var legacyConfig = Path.Combine(_exeDirectory, "config");
        Directory.CreateDirectory(legacyConfig);
        var legacyRules = Path.Combine(legacyConfig, "rules.json");
        File.WriteAllText(legacyRules, "{\"AuthToken\":\"legacy-token\"}");

        var paths = AppPaths.Resolve(_exeDirectory, _localAppData);
        Assert.False(File.Exists(paths.RulesFilePath));

        Assert.True(paths.TryMigrateLegacyRules());
        Assert.True(File.Exists(paths.RulesFilePath));
        Assert.Contains("legacy-token", File.ReadAllText(paths.RulesFilePath), StringComparison.Ordinal);
        // 迁移是复制而非移动，旧文件必须保留。
        Assert.True(File.Exists(legacyRules));

        // 幂等：再次调用不再复制，也不覆盖已存在的目标文件。
        Assert.False(paths.TryMigrateLegacyRules());
    }

    [Fact]
    public void TryMigrateLegacyRules_SkipsWhenTargetExistsOrPortable()
    {
        var legacyConfig = Path.Combine(_exeDirectory, "config");
        Directory.CreateDirectory(legacyConfig);
        File.WriteAllText(Path.Combine(legacyConfig, "rules.json"), "{\"AuthToken\":\"legacy-token\"}");

        var installed = AppPaths.Resolve(_exeDirectory, _localAppData);
        Directory.CreateDirectory(installed.ConfigDirectory);
        File.WriteAllText(installed.RulesFilePath, "{\"AuthToken\":\"fresh-token\"}");

        Assert.False(installed.TryMigrateLegacyRules());
        Assert.Contains("fresh-token", File.ReadAllText(installed.RulesFilePath), StringComparison.Ordinal);

        // 便携模式下配置本来就在 exe 同级，无需迁移。
        File.WriteAllText(Path.Combine(_exeDirectory, "portable.flag"), string.Empty);
        var portable = AppPaths.Resolve(_exeDirectory, _localAppData);
        Assert.False(portable.TryMigrateLegacyRules());
    }
}
