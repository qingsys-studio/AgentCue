namespace AgentCue.Core.Storage;

/// <summary>
/// 应用数据根目录的唯一解析入口。
/// <para>
/// 主进程与 <c>--emit</c> 极速子命令必须经由本类取路径，否则会出现
/// “主进程写 LocalAppData、子命令读安装目录”的错位，导致子命令拿不到
/// <c>rules.json</c> 里的端口与令牌而出现 401。
/// </para>
/// <para>
/// 解析规则：若可执行文件同级目录存在 <c>portable.flag</c>，则回退为便携模式
/// （数据根目录 = 可执行文件目录）；否则使用
/// <c>%LOCALAPPDATA%\AgentCue</c>。除探测该标记文件外不做任何 I/O，便于测试。
/// </para>
/// </summary>
public sealed class AppPaths
{
    /// <summary>LocalAppData 下的应用目录名。</summary>
    public const string AppFolderName = "AgentCue";

    /// <summary>便携模式标记文件名（位于可执行文件同级目录）。</summary>
    public const string PortableFlagFileName = "portable.flag";

    public const string ConfigFolderName = "config";

    public const string DataFolderName = "data";

    public const string RulesFileName = "rules.json";

    public const string QueueSnapshotFileName = "queue.snapshot.json";

    public const string DiagnosticsLogFileName = "diagnostics.log";

    private AppPaths(string rootDirectory, string executableDirectory, bool isPortable)
    {
        RootDirectory = rootDirectory;
        ExecutableDirectory = executableDirectory;
        IsPortable = isPortable;
    }

    /// <summary>
    /// 当前进程使用的路径集合。首次访问时解析一次并缓存，
    /// 因此主进程与同目录的 <c>--emit</c> 进程必然会得到同一份结果。
    /// </summary>
    public static AppPaths Current { get; } = Resolve();

    /// <summary>数据根目录（配置与运行期数据的共同父目录）。</summary>
    public string RootDirectory { get; }

    /// <summary>可执行文件所在目录（安装目录或绿色版目录）。</summary>
    public string ExecutableDirectory { get; }

    /// <summary>是否处于便携模式（由 <c>portable.flag</c> 触发）。</summary>
    public bool IsPortable { get; }

    public string ConfigDirectory => Path.Combine(RootDirectory, ConfigFolderName);

    public string RulesFilePath => Path.Combine(ConfigDirectory, RulesFileName);

    public string DataDirectory => Path.Combine(RootDirectory, DataFolderName);

    public string QueueSnapshotPath => Path.Combine(DataDirectory, QueueSnapshotFileName);

    public string DiagnosticsLogPath => Path.Combine(DataDirectory, DiagnosticsLogFileName);

    /// <summary>
    /// 解析路径集合。参数只为隔离测试而存在，生产代码直接调用 <see cref="Resolve(string?, string?)"/>。
    /// </summary>
    /// <param name="executableDirectory">可执行文件目录，默认 <see cref="AppContext.BaseDirectory"/>。</param>
    /// <param name="localAppDataDirectory">LocalAppData 目录，默认来自 <see cref="Environment.SpecialFolder"/>。</param>
    public static AppPaths Resolve(string? executableDirectory = null, string? localAppDataDirectory = null)
    {
        var exeDirectory = Normalize(executableDirectory)
            ?? Normalize(AppContext.BaseDirectory)
            ?? AppContext.BaseDirectory;

        if (File.Exists(Path.Combine(exeDirectory, PortableFlagFileName)))
        {
            return new AppPaths(exeDirectory, exeDirectory, isPortable: true);
        }

        var localAppData = Normalize(localAppDataDirectory);
        if (localAppData is null)
        {
            localAppData = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }

        // 极端兜底：LocalAppData 不可用时退回可执行文件目录，绝不让路径解析抛异常。
        if (localAppData is null)
        {
            return new AppPaths(exeDirectory, exeDirectory, isPortable: true);
        }

        return new AppPaths(Path.Combine(localAppData, AppFolderName), exeDirectory, isPortable: false);
    }

    /// <summary>显式指定数据根目录（测试或特殊部署用），不参与 <c>portable.flag</c> 探测。</summary>
    public static AppPaths AtRoot(string rootDirectory, string? executableDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var root = Path.GetFullPath(rootDirectory);
        return new AppPaths(root, Normalize(executableDirectory) ?? root, isPortable: false);
    }

    /// <summary>
    /// 兼容迁移：绿色版时代的配置放在可执行文件同级 <c>config\rules.json</c>。
    /// 升级到安装版后，若新位置尚无配置而旧位置存在，则静默复制一份过去
    /// （不删除旧文件），确保端口与鉴权令牌延续，避免 <c>--emit</c> 鉴权失败。
    /// </summary>
    /// <returns>确实发生了复制时返回 <c>true</c>。</returns>
    public bool TryMigrateLegacyRules()
    {
        if (IsPortable || File.Exists(RulesFilePath))
        {
            return false;
        }

        var legacyPath = Path.Combine(ExecutableDirectory, ConfigFolderName, RulesFileName);
        if (!File.Exists(legacyPath) || SameDirectory(ExecutableDirectory, RootDirectory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            File.Copy(legacyPath, RulesFilePath, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool SameDirectory(string left, string right)
    {
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? Normalize(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
