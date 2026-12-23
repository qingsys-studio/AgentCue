using System.IO;
using System.IO.Compression;
using System.Text;
using AgentCue.App.Services;

namespace AgentCue.App.Tests;

/// <summary>
/// 浏览器扩展「版本比对与自动展开」逻辑的守护测试。
/// <para>
/// 四个必测场景：首次展开、同版本跳过、高版本覆盖更新、
/// 以及目标路径必须落在测试自己的临时目录里（绝不触碰真实 <c>%LOCALAPPDATA%</c>）。
/// </para>
/// <para>
/// 所有测试都通过 <see cref="BrowserExtensionDeployer.Sync"/> 的显式
/// <c>targetDirectory</c> 参数注入沙箱路径，不使用 <c>AppPaths.Current</c>；
/// 诊断日志一律关闭，保证零真实落盘。
/// </para>
/// </summary>
public class BrowserExtensionDeployerTests : IDisposable
{
    private const string ManifestV1 = """{"manifest_version":3,"name":"AgentCue Browser Bridge","version":"1.0.0"}""";
    private const string ManifestV2 = """{"manifest_version":3,"name":"AgentCue Browser Bridge","version":"1.1.0"}""";

    private readonly string _sandbox;

    public BrowserExtensionDeployerTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), "agentcue-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_sandbox);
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

        GC.SuppressFinalize(this);
    }

    /// <summary>沙箱内的目标目录，与真实 LocalAppData 完全隔离。</summary>
    private string Target => Path.Combine(_sandbox, BrowserExtensionDeployer.FolderName);

    // ---------------------------------------------------------------
    // 必测场景 1：首次展开
    // ---------------------------------------------------------------

    [Fact]
    public void Sync_FirstRun_ExtractsAllFilesAndReportsDeployed()
    {
        using var archive = BuildArchive(ManifestV1);

        var result = BrowserExtensionDeployer.Sync(Target, archive, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Deployed, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.Equal("1.0.0", result.BundledVersion);
        Assert.Null(result.PreviousVersion);
        Assert.Equal("1.0.0", result.InstalledVersion);

        // 目标目录与关键文件都必须真实落盘。
        Assert.True(Directory.Exists(Target));
        foreach (var name in BrowserExtensionDeployer.RequiredFiles)
        {
            Assert.True(File.Exists(Path.Combine(Target, name)), "缺少关键文件: " + name);
        }

        // 子目录结构也要保留（icons\icon16.png 这类）。
        Assert.True(File.Exists(Path.Combine(Target, "icons", "icon16.png")));
    }

    [Fact]
    public void Sync_FirstRun_WritesManifestWithBundledVersion()
    {
        using var archive = BuildArchive(ManifestV1);

        BrowserExtensionDeployer.Sync(Target, archive, diagnosticsEnabled: false);

        var manifest = File.ReadAllText(Path.Combine(Target, "manifest.json"));
        Assert.Contains("\"version\":\"1.0.0\"", manifest, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------
    // 必测场景 2：同版本跳过
    // ---------------------------------------------------------------

    [Fact]
    public void Sync_SameVersion_SkipsWithoutTouchingFiles()
    {
        using (var first = BuildArchive(ManifestV1))
        {
            BrowserExtensionDeployer.Sync(Target, first, diagnosticsEnabled: false);
        }

        // 记录一个"哨兵"时间戳，用来证明第二次没有重写文件。
        var manifestPath = Path.Combine(Target, "manifest.json");
        var sentinel = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(manifestPath, sentinel);

        using var second = BuildArchive(ManifestV1);
        var result = BrowserExtensionDeployer.Sync(Target, second, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Skipped, result.Outcome);
        Assert.True(result.Succeeded);
        Assert.Equal("1.0.0", result.BundledVersion);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.Equal(sentinel, File.GetLastWriteTimeUtc(manifestPath));
    }

    // ---------------------------------------------------------------
    // 必测场景 3：高版本覆盖更新
    // ---------------------------------------------------------------

    [Fact]
    public void Sync_NewerVersion_OverwritesAndReportsTransition()
    {
        using (var oldArchive = BuildArchive(ManifestV1))
        {
            BrowserExtensionDeployer.Sync(Target, oldArchive, diagnosticsEnabled: false);
        }

        // 模拟用户目录里残留了一个旧版本独有的文件：
        // 覆盖更新不负责删除，但必须保证核心文件被换成新版本。
        File.WriteAllText(Path.Combine(Target, "stale.txt"), "old");

        using var newArchive = BuildArchive(ManifestV2);
        var result = BrowserExtensionDeployer.Sync(Target, newArchive, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Deployed, result.Outcome);
        Assert.Equal("1.1.0", result.BundledVersion);
        Assert.Equal("1.0.0", result.PreviousVersion);
        Assert.Equal("1.1.0", result.InstalledVersion);

        var manifest = File.ReadAllText(Path.Combine(Target, "manifest.json"));
        Assert.Contains("\"version\":\"1.1.0\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_DowngradeVersion_AlsoOverwrites()
    {
        // 内置包版本低于目录里已有的版本（例如用户装过内测版后回退到正式版），
        // 也必须以"内置包为准"覆盖，否则界面与扩展协议会长期错配。
        using (var newer = BuildArchive(ManifestV2))
        {
            BrowserExtensionDeployer.Sync(Target, newer, diagnosticsEnabled: false);
        }

        using var older = BuildArchive(ManifestV1);
        var result = BrowserExtensionDeployer.Sync(Target, older, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Deployed, result.Outcome);
        Assert.Equal("1.0.0", result.InstalledVersion);
    }

    // ---------------------------------------------------------------
    // 必测场景 4：目标路径隔离
    // ---------------------------------------------------------------

    [Fact]
    public void ResolveTargetDirectory_IsUnderGivenRoot_NotRealLocalAppData()
    {
        var resolved = BrowserExtensionDeployer.ResolveTargetDirectory(_sandbox);

        Assert.StartsWith(Path.GetFullPath(_sandbox), resolved, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(BrowserExtensionDeployer.FolderName, resolved, StringComparison.Ordinal);

        // 绝不能落到真实用户目录。
        var realLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(realLocalAppData))
        {
            Assert.DoesNotContain(
                Path.Combine(realLocalAppData, "AgentCue"),
                resolved,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Sync_OnlyTouchesSandbox_LeavesNoFilesOutsideIt()
    {
        using var archive = BuildArchive(ManifestV1);

        BrowserExtensionDeployer.Sync(Target, archive, diagnosticsEnabled: false);

        // 沙箱根下应当只有目标目录这一项。
        var entries = Directory.GetFileSystemEntries(_sandbox);
        Assert.Single(entries);
        Assert.Equal(Path.GetFullPath(Target), Path.GetFullPath(entries[0]));
    }

    // ---------------------------------------------------------------
    // 容错：绝不阻断启动
    // ---------------------------------------------------------------

    [Fact]
    public void Sync_NullArchive_ReturnsFailedWithoutThrowing()
    {
        var result = BrowserExtensionDeployer.Sync(Target, archive: null, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Failed, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void Sync_ArchiveWithoutManifest_ReturnsFailedWithoutThrowing()
    {
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "background.js", "// no manifest here");
        }

        var result = BrowserExtensionDeployer.Sync(Target, archive, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Failed, result.Outcome);
        Assert.Contains("manifest", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sync_InvalidTargetPath_ReturnsFailedWithoutThrowing()
    {
        using var archive = BuildArchive(ManifestV1);

        // 含 NUL 的路径会让 Path.GetFullPath 抛异常，必须被内部吞掉。
        var result = BrowserExtensionDeployer.Sync("\0invalid\0path", archive, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void Sync_EmptyTargetPath_ReturnsFailed()
    {
        using var archive = BuildArchive(ManifestV1);

        Assert.Equal(ExtensionDeployOutcome.Failed,
            BrowserExtensionDeployer.Sync("", archive, diagnosticsEnabled: false).Outcome);
        Assert.Equal(ExtensionDeployOutcome.Failed,
            BrowserExtensionDeployer.Sync("   ", archive, diagnosticsEnabled: false).Outcome);
    }

    [Fact]
    public void Sync_MissingKeyFile_TriggersRedeployEvenWhenVersionMatches()
    {
        using (var first = BuildArchive(ManifestV1))
        {
            BrowserExtensionDeployer.Sync(Target, first, diagnosticsEnabled: false);
        }

        // 用户误删了一个关键文件：版本号还对，但扩展已经加载失败。
        File.Delete(Path.Combine(Target, "background.js"));

        using var second = BuildArchive(ManifestV1);
        var result = BrowserExtensionDeployer.Sync(Target, second, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Deployed, result.Outcome);
        Assert.True(File.Exists(Path.Combine(Target, "background.js")));
    }

    [Fact]
    public void Sync_CorruptInstalledManifest_TreatedAsMissingVersion()
    {
        using (var first = BuildArchive(ManifestV1))
        {
            BrowserExtensionDeployer.Sync(Target, first, diagnosticsEnabled: false);
        }

        File.WriteAllText(Path.Combine(Target, "manifest.json"), "{ not json");

        using var second = BuildArchive(ManifestV1);
        var result = BrowserExtensionDeployer.Sync(Target, second, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Deployed, result.Outcome);
        Assert.Null(result.PreviousVersion);
    }

    // ---------------------------------------------------------------
    // 读取辅助
    // ---------------------------------------------------------------

    [Fact]
    public void ReadInstalledVersion_ReturnsNull_WhenDirectoryMissing()
    {
        Assert.Null(BrowserExtensionDeployer.ReadInstalledVersion(Path.Combine(_sandbox, "nope")));
    }

    [Fact]
    public void ReadInstalledVersion_TrimsWhitespace()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(
            Path.Combine(Target, "manifest.json"),
            """{"version":"  2.3.4  "}""");

        Assert.Equal("2.3.4", BrowserExtensionDeployer.ReadInstalledVersion(Target));
    }

    [Fact]
    public void ReadInstalledVersion_ReturnsNull_WhenVersionMissingOrNotString()
    {
        Directory.CreateDirectory(Target);
        var manifestPath = Path.Combine(Target, "manifest.json");

        File.WriteAllText(manifestPath, """{"name":"no version"}""");
        Assert.Null(BrowserExtensionDeployer.ReadInstalledVersion(Target));

        File.WriteAllText(manifestPath, """{"version":110}""");
        Assert.Null(BrowserExtensionDeployer.ReadInstalledVersion(Target));

        File.WriteAllText(manifestPath, """{"version":"   "}""");
        Assert.Null(BrowserExtensionDeployer.ReadInstalledVersion(Target));
    }

    // ---------------------------------------------------------------
    // 内嵌资源：真实程序集里必须存在，且内容与源目录一致
    // ---------------------------------------------------------------

    [Fact]
    public void EmbeddedArchive_ExistsInAppAssembly()
    {
        var assembly = typeof(BrowserExtensionDeployer).Assembly;

        Assert.Contains(BrowserExtensionDeployer.ResourceName, assembly.GetManifestResourceNames());
    }

    [Fact]
    public void EmbeddedArchive_ContainsEveryRequiredFile()
    {
        using var stream = BrowserExtensionDeployer.OpenEmbeddedArchive();
        Assert.NotNull(stream);

        using var zip = new ZipArchive(stream!, ZipArchiveMode.Read);
        var names = zip.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name))
            .Select(entry => entry.FullName.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var required in BrowserExtensionDeployer.RequiredFiles)
        {
            Assert.Contains(required, names);
        }

        // 图标三档必须齐全，否则浏览器工具栏会显示空白。
        Assert.Contains("icons/icon16.png", names);
        Assert.Contains("icons/icon48.png", names);
        Assert.Contains("icons/icon128.png", names);
    }

    [Fact]
    public void EmbeddedArchive_ManifestIsValidJsonWithVersion()
    {
        using var stream = BrowserExtensionDeployer.OpenEmbeddedArchive();
        Assert.NotNull(stream);

        using var zip = new ZipArchive(stream!, ZipArchiveMode.Read);
        var entry = zip.GetEntry("manifest.json");
        Assert.NotNull(entry);

        using var reader = new StreamReader(entry!.Open());
        var json = reader.ReadToEnd();

        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(3, document.RootElement.GetProperty("manifest_version").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("version").GetString()));
    }

    [Fact]
    public void EmbeddedArchive_DoesNotShipBuildNoise()
    {
        using var stream = BrowserExtensionDeployer.OpenEmbeddedArchive();
        Assert.NotNull(stream);

        using var zip = new ZipArchive(stream!, ZipArchiveMode.Read);

        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            Assert.DoesNotContain(".map", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".md", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".log", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Thumbs.db", name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EndToEnd_DeployFromRealEmbeddedArchive_ThenSkipOnSecondRun()
    {
        // 用真实内嵌包跑一遍完整链路：展开 → 校验 → 再同步应当跳过。
        using (var first = BrowserExtensionDeployer.OpenEmbeddedArchive())
        {
            var deployed = BrowserExtensionDeployer.Sync(Target, first, diagnosticsEnabled: false);
            Assert.Equal(ExtensionDeployOutcome.Deployed, deployed.Outcome);
            Assert.True(deployed.Succeeded);
        }

        using var second = BrowserExtensionDeployer.OpenEmbeddedArchive();
        var skipped = BrowserExtensionDeployer.Sync(Target, second, diagnosticsEnabled: false);

        Assert.Equal(ExtensionDeployOutcome.Skipped, skipped.Outcome);
        Assert.Equal(skipped.BundledVersion, skipped.InstalledVersion);
    }

    // ---------------------------------------------------------------
    // 测试辅助
    // ---------------------------------------------------------------

    /// <summary>
    /// 造一个与真实扩展同构的最小压缩包：
    /// 关键文件齐全、带 icons 子目录、manifest 版本可控。
    /// </summary>
    private static MemoryStream BuildArchive(string manifestJson)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", manifestJson);
            WriteEntry(zip, "background.js", "// background");
            WriteEntry(zip, "content.js", "// content");
            WriteEntry(zip, "injected.js", "// injected");
            WriteEntry(zip, "popup.html", "<html></html>");
            WriteEntry(zip, "popup.js", "// popup");
            WriteEntry(zip, "icons/icon16.png", "png16");
            WriteEntry(zip, "icons/icon48.png", "png48");
            WriteEntry(zip, "icons/icon128.png", "png128");
        }

        stream.Position = 0;
        return stream;
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
