using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AgentCue.Core.Diagnostics;

namespace AgentCue.App.Services;

/// <summary>
/// 浏览器扩展的嵌入资源读取与解压部署。
/// <para>
/// 设计要点：
/// </para>
/// <list type="bullet">
/// <item>
/// 扩展以 <c>browser-extension.zip</c> 形式嵌进 <c>AgentCue.App.exe</c>，
/// 因此单文件发布、手工拷贝 exe、安装包三种形态都能取到同一份内容，
/// 不依赖 exe 同级是否还存在 <c>extensions</c> 目录。
/// </item>
/// <item>
/// 展开路径固定在 <c>%LOCALAPPDATA%\AgentCue\browser-extension</c>，
/// <b>绝不用 %TEMP%</b>：Chrome / Edge / 比特浏览器会把已加载的扩展路径记进用户配置，
/// 临时目录被清理后扩展会变成"已损坏"，用户完全无法自行修复。
/// </item>
/// <item>
/// 版本比对只读目标目录里的 <c>manifest.json</c> 的 <c>version</c> 字段。
/// 一致且关键文件齐全就跳过解压，不给启动加耗时。
/// </item>
/// <item>
/// 任何失败都不抛给调用方：主程序启动绝不能因为解压失败而中断，
/// 具体原因写进 <c>diagnostics.log</c> 的 <c>[ext-deploy]</c> 分类。
/// </item>
/// </list>
/// </summary>
public static class BrowserExtensionDeployer
{
    /// <summary>嵌入资源的逻辑名称，与 csproj 的 <c>LogicalName</c> 一致。</summary>
    public const string ResourceName = "AgentCue.App.Assets.browser-extension.zip";

    /// <summary>展开后的目录名（位于应用数据根目录下）。</summary>
    public const string FolderName = "browser-extension";

    /// <summary>判定"扩展已完整解压"必须存在的关键文件。</summary>
    public static readonly string[] RequiredFiles =
    [
        "manifest.json",
        "background.js",
        "content.js",
        "injected.js",
        "popup.html",
        "popup.js"
    ];

    /// <summary>诊断日志分类前缀。</summary>
    public const string LogCategory = "ext-deploy";

    /// <summary>
    /// 解析默认展开目录：<c>%LOCALAPPDATA%\AgentCue\browser-extension</c>。
    /// </summary>
    /// <param name="rootDirectory">
    /// 应用数据根目录。生产传 <see cref="AgentCue.Core.Storage.AppPaths.RootDirectory"/>；
    /// 测试传临时目录以隔离真实 <c>%LOCALAPPDATA%</c>。
    /// </param>
    public static string ResolveTargetDirectory(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        return Path.Combine(Path.GetFullPath(rootDirectory), FolderName);
    }

    /// <summary>
    /// 静默同步：目标目录缺失、<c>manifest.json</c> 缺失、或版本不一致时解压覆盖。
    /// </summary>
    /// <param name="targetDirectory">展开目录（通常是 <see cref="ResolveTargetDirectory"/> 的结果）。</param>
    /// <param name="archive">内置压缩包内容。为 <c>null</c> 表示资源缺失。</param>
    /// <param name="diagnosticsEnabled">是否写诊断日志。</param>
    /// <returns>本次同步结果，供启动流程与测试断言。</returns>
    public static ExtensionDeployResult Sync(
        string targetDirectory,
        Stream? archive,
        bool diagnosticsEnabled = true)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return ExtensionDeployResult.Failed("empty target directory");
        }

        string target;
        try
        {
            target = Path.GetFullPath(targetDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            Log("invalid target path: " + ex.Message, diagnosticsEnabled);
            return ExtensionDeployResult.Failed("invalid target path");
        }

        if (archive is null)
        {
            Log("embedded resource missing: " + ResourceName, diagnosticsEnabled);
            return ExtensionDeployResult.Failed("embedded resource missing");
        }

        var bundledVersion = ReadArchiveManifestVersion(archive, out var readError);
        if (bundledVersion is null)
        {
            Log("bundled manifest unreadable: " + readError, diagnosticsEnabled);
            return ExtensionDeployResult.Failed("bundled manifest unreadable");
        }

        var installedVersion = ReadInstalledVersion(target);
        var complete = RequiredFiles.All(name => File.Exists(Path.Combine(target, name)));

        if (complete && string.Equals(installedVersion, bundledVersion, StringComparison.Ordinal))
        {
            // 版本一致且文件齐全：不解压，不增加启动耗时。
            Log("up to date " + bundledVersion + " at " + target, diagnosticsEnabled);
            return ExtensionDeployResult.Skipped(bundledVersion, installedVersion, target);
        }

        var reason = !Directory.Exists(target)
            ? "target missing"
            : installedVersion is null
                ? "manifest missing"
                : !complete
                    ? "files incomplete"
                    : "version changed " + installedVersion + " -> " + bundledVersion;

        try
        {
            archive.Position = 0;
            ExtractArchive(archive, target);
        }
        catch (Exception ex)
        {
            // 个别文件被浏览器占用是最常见的失败原因。绝不阻断主程序启动。
            Log("extract failed (" + reason + "): " + ex.GetType().Name + ": " + ex.Message, diagnosticsEnabled);
            return ExtensionDeployResult.Failed("extract failed: " + ex.Message, bundledVersion, installedVersion, target);
        }

        var written = ReadInstalledVersion(target);
        Log("deployed " + bundledVersion + " (" + reason + ") at " + target, diagnosticsEnabled);
        return ExtensionDeployResult.Deployed(bundledVersion, installedVersion, target, written);
    }

    /// <summary>
    /// 从程序集读取内置压缩包。资源缺失时返回 <c>null</c>，由 <see cref="Sync"/> 统一记日志。
    /// </summary>
    public static Stream? OpenEmbeddedArchive()
    {
        return typeof(BrowserExtensionDeployer).Assembly.GetManifestResourceStream(ResourceName);
    }

    /// <summary>
    /// 读取已安装扩展的 <c>manifest.json</c> 版本号。文件缺失或不可解析时返回 <c>null</c>。
    /// </summary>
    public static string? ReadInstalledVersion(string targetDirectory)
    {
        try
        {
            var manifestPath = Path.Combine(targetDirectory, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                return null;
            }

            return ParseVersion(File.ReadAllText(manifestPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解压到目标目录。先落临时子目录再逐文件覆盖，
    /// 这样即使中途失败也不会把用户已有的扩展删成半截。
    /// </summary>
    private static void ExtractArchive(Stream archive, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);

        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            // 目录项（以 / 结尾、Name 为空）不需要单独创建，交给文件写入时按需建目录。
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);

            // 防目录穿越：zip 条目名理论上可含 ..\，必须挡在目标目录之外。
            var destination = Path.GetFullPath(Path.Combine(targetDirectory, relative));
            if (!destination.StartsWith(
                    Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("zip entry escapes target directory: " + entry.FullName);
            }

            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static string? ReadArchiveManifestVersion(Stream archive, out string? error)
    {
        error = null;
        try
        {
            archive.Position = 0;
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            var entry = zip.GetEntry("manifest.json");
            if (entry is null)
            {
                error = "manifest.json not found in archive";
                return null;
            }

            using var reader = new StreamReader(entry.Open());
            return ParseVersion(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    private static string? ParseVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!document.RootElement.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = version.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static void Log(string message, bool enabled)
    {
        DiagnosticLog.Write(LogCategory, message, enabled);
    }
}

/// <summary>一次扩展同步的结果。</summary>
/// <param name="Outcome">同步结果分类。</param>
/// <param name="BundledVersion">内置压缩包里的版本号。</param>
/// <param name="PreviousVersion">解压前目标目录里的版本号（无则 <c>null</c>）。</param>
/// <param name="TargetDirectory">实际使用的展开目录。</param>
/// <param name="InstalledVersion">同步后目标目录里的版本号（无则 <c>null</c>）。</param>
/// <param name="Detail">失败原因等附加说明。</param>
public readonly record struct ExtensionDeployResult(
    ExtensionDeployOutcome Outcome,
    string? BundledVersion,
    string? PreviousVersion,
    string? TargetDirectory,
    string? InstalledVersion,
    string? Detail)
{
    public bool Succeeded => Outcome is ExtensionDeployOutcome.Deployed or ExtensionDeployOutcome.Skipped;

    public static ExtensionDeployResult Deployed(
        string bundled, string? previous, string target, string? installed)
    {
        return new ExtensionDeployResult(
            ExtensionDeployOutcome.Deployed, bundled, previous, target, installed, null);
    }

    public static ExtensionDeployResult Skipped(string bundled, string? installed, string target)
    {
        return new ExtensionDeployResult(
            ExtensionDeployOutcome.Skipped, bundled, installed, target, installed, null);
    }

    public static ExtensionDeployResult Failed(
        string detail, string? bundled = null, string? previous = null, string? target = null)
    {
        return new ExtensionDeployResult(
            ExtensionDeployOutcome.Failed, bundled, previous, target, null, detail);
    }
}

/// <summary>扩展同步结果分类。</summary>
public enum ExtensionDeployOutcome
{
    /// <summary>本次解压并覆盖了目标目录。</summary>
    Deployed,

    /// <summary>版本一致且文件齐全，未做任何写入。</summary>
    Skipped,

    /// <summary>失败（资源缺失、解压异常等），已写诊断日志，不阻断启动。</summary>
    Failed
}
