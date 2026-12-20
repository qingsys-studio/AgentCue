using System.Globalization;
using System.Text;
using AgentCue.Core.Storage;

namespace AgentCue.Core.Diagnostics;

public static class DiagnosticLog
{
    /// <summary>单个日志文件上限。超过即轮转归档，避免长期运行后无限膨胀。</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    /// <summary>轮转保留的归档份数（<c>.1</c> 最新，<c>.3</c> 最旧）。</summary>
    public const int MaxArchives = 3;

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
                    Rotate(path);
                }

                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// 轮转：<c>log</c> → <c>log.1</c> → <c>log.2</c> → <c>log.3</c>，最旧的被丢弃。
    /// <para>
    /// 用"移位"而不是"按时间戳新建文件"，是为了让路径可预测——
    /// 排查时永远先看 <c>diagnostics.log</c>，需要历史再看 <c>.1</c>/<c>.2</c>/<c>.3</c>。
    /// </para>
    /// </summary>
    private static void Rotate(string path)
    {
        try
        {
            var oldest = ArchivePath(path, MaxArchives);
            if (File.Exists(oldest))
            {
                File.Delete(oldest);
            }

            for (var index = MaxArchives - 1; index >= 1; index--)
            {
                var source = ArchivePath(path, index);
                if (File.Exists(source))
                {
                    File.Move(source, ArchivePath(path, index + 1), overwrite: true);
                }
            }

            File.Move(path, ArchivePath(path, 1), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 轮转失败不能阻断写日志：退化为原地截断，至少保证后续行还能落盘。
            Trim(path);
        }
    }

    private static string ArchivePath(string path, int index)
    {
        return path + "." + index.ToString(CultureInfo.InvariantCulture);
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
