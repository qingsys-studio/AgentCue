using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentCue.Core.Storage;

namespace AgentCue.Core.Config;

public sealed class ConfigLoader
{
    /// <summary>
    /// 历史遗留的相对路径名。仅用于兼容旧调用方与文档说明，
    /// 实际默认路径由 <see cref="AppPaths.Current"/> 解析，避免安装版与便携版错位。
    /// </summary>
    public const string DefaultRelativePath = "config/rules.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>默认配置文件路径（来自 <see cref="AppPaths.Current"/>），供自检与测试断言使用。</summary>
    public static string ResolveDefaultPath() => AppPaths.Current.RulesFilePath;

    /// <summary>
    /// 加载配置；<paramref name="filePath"/> 为空时使用 <see cref="AppPaths.Current"/> 的
    /// <see cref="AppPaths.RulesFilePath"/>，保证与主进程/子命令同源。
    /// </summary>
    public RulesConfig LoadOrCreate(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? AppPaths.Current.RulesFilePath : filePath;
        if (!File.Exists(path))
        {
            var created = RulesConfig.CreateDefault();
            Save(path, created);
            return created;
        }

        var json = File.ReadAllText(path);
        var loaded = JsonSerializer.Deserialize<RulesConfig>(json, Options);
        if (loaded is null)
        {
            throw new InvalidDataException($"无法解析配置文件: {path}");
        }

        loaded.NotificationKeywords ??= new List<string>();
        loaded.AuthToken ??= string.Empty;
        loaded.FeedbackEndpoint ??= string.Empty;
        loaded.UpdateManifestUrl ??= string.Empty;
        // 旧文件没有 SchemaVersion 时，个别反序列化路径会落到 0。统一抬回当前默认版本。
        if (loaded.SchemaVersion < 1)
        {
            loaded.SchemaVersion = 1;
        }

        return loaded;
    }

    public void Save(string filePath, RulesConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(config);

        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(config, Options);
            // 无 BOM 的 UTF-8：保证生成的 rules.json 是干净、可被任意工具读取的纯 JSON 文本。
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
