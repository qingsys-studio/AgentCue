using System.Globalization;
using System.Text;
using AgentCue.Core.Storage;

namespace AgentCue.Core.Diagnostics;

public static class DiagnosticLog
{
    public const int MaxBytes = 1024 * 1024;

    private static readonly object Gate = new();

    /// <summary>
    /// 诊断日志路径。默认取 <see cref="AppPaths.Current"/> 的 <see cref="AppPaths.DiagnosticsLogPath"/>，
    /// 保证与主进程、<c>--emit</c> 子命令读写同一个数据根目录。
    /// </summary>
    public static string ResolvePath() => AppPaths.Current.DiagnosticsLogPath;

    public static void Write(string category, string message, bool enabled = true)
    {
        WriteTo(AppPaths.Current.DiagnosticsLogPath, category, message, enabled);
    }

    /// <summary>写入指定日志文件（测试或特殊部署用）。</summary>
    public static void WriteTo(string path, string category, string message, bool enabled = true)
    {
        if (!enabled || string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var line = string.Concat(
                DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                " [",
                category,
                "] ",
                message,
                Environment.NewLine);
            lock (Gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes)
                {
                    Trim(path);
                }

                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    private static void Trim(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        const int keepBytes = 256 * 1024;
        var keep = text.Length > keepBytes ? text[^keepBytes..] : string.Empty;
        var cut = keep.IndexOf('\n');
        if (cut >= 0 && cut + 1 < keep.Length)
        {
            keep = keep[(cut + 1)..];
        }

        File.WriteAllText(path, keep, Encoding.UTF8);
    }
}
