using System.Globalization;
using System.IO;
using System.Text;
using AgentCue.Core.Services;

namespace AgentCue.App.Services;

/// <summary>
/// 把未捕获异常写成脱敏崩溃日志。写入过程自身的失败被吞掉，避免日志器二次崩溃。
/// </summary>
public static class CrashReportService
{
    public static string BuildReport(
        Exception exception,
        string version,
        string osVersion,
        DateTimeOffset timestamp,
        string? currentUserName = null,
        string? authToken = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var builder = new StringBuilder();
        builder.Append("Time: ").AppendLine(timestamp.ToString("O", CultureInfo.InvariantCulture));
        builder.Append("Version: ").AppendLine(version ?? string.Empty);
        builder.Append("OS: ").AppendLine(osVersion ?? string.Empty);
        builder.Append("Type: ").AppendLine(exception.GetType().FullName);
        builder.Append("Message: ").AppendLine(exception.Message);
        builder.AppendLine(exception.ToString());
        return FeedbackSanitizer.Sanitize(builder.ToString(), currentUserName, authToken);
    }

    /// <summary>
    /// 写入 <c>crash-yyyyMMdd-HHmmss.log</c>。成功时返回脱敏文本；任何失败返回 <c>null</c>。
    /// </summary>
    public static string? TryWrite(
        Exception exception,
        string dataDirectory,
        DateTimeOffset? timestamp = null,
        string? version = null,
        string? osVersion = null,
        string? currentUserName = null,
        string? authToken = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dataDirectory))
            {
                return null;
            }

            var when = timestamp ?? DateTimeOffset.Now;
            var report = BuildReport(
                exception,
                version ?? "0.0.1",
                osVersion ?? Environment.OSVersion.VersionString,
                when,
                currentUserName,
                authToken);
            Directory.CreateDirectory(dataDirectory);
            var name = "crash-" + when.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log";
            var path = Path.Combine(dataDirectory, name);
            File.WriteAllText(path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return report;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
