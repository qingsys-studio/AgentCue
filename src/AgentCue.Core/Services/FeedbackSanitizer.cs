using System.Text;
using System.Text.RegularExpressions;

namespace AgentCue.Core.Services;

/// <summary>
/// 反馈与崩溃日志共用的强制脱敏器。只做纯文本替换，不读磁盘、不访问网络。
/// </summary>
public static partial class FeedbackSanitizer
{
    public const string UserPlaceholder = "<USER>";

    public const string PathPlaceholder = "<PATH>";

    public const string SecretPlaceholder = "<REDACTED>";

    public const string EmailPlaceholder = "<EMAIL>";

    public const string UserPathPlaceholder = @"C:\Users\<USER>";

    /// <summary>
    /// 脱敏一段可能含本机路径、用户名或密钥的文本。
    /// </summary>
    /// <param name="input">原始文本。空值按空字符串处理。</param>
    /// <param name="currentUserName">当前用户名，出现处替换为 <c>&lt;USER&gt;</c>。</param>
    /// <param name="authToken">调用方持有的令牌，出现处替换为 <c>&lt;REDACTED&gt;</c>。</param>
    /// <param name="redactEmails">为 false 时保留邮箱。反馈联系方式是用户主动留下的回访地址，正文和诊断摘要仍脱敏。</param>
    public static string Sanitize(string? input, string? currentUserName = null, string? authToken = null, bool redactEmails = true)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var text = input;
        if (!string.IsNullOrEmpty(authToken))
        {
            text = ReplaceIgnoreCase(text, authToken, SecretPlaceholder);
        }

        text = AuthorizationRegex().Replace(text, "Authorization: " + SecretPlaceholder);
        text = BearerRegex().Replace(text, "Bearer " + SecretPlaceholder);
        text = HexSecretRegex().Replace(text, SecretPlaceholder);
        text = UrlCredentialRegex().Replace(text, "$1" + SecretPlaceholder + "@");
        text = UrlQuerySecretRegex().Replace(text, "$1" + SecretPlaceholder);
        if (redactEmails)
        {
            text = EmailRegex().Replace(text, EmailPlaceholder);
        }

        if (!string.IsNullOrWhiteSpace(currentUserName) && currentUserName.Trim().Length >= 2)
        {
            text = ReplaceIgnoreCase(text, currentUserName.Trim(), UserPlaceholder);
        }

        // 先把用户目录换成哨兵，避免下一步把已经脱敏的 C:\Users\<USER> 再次收成 <PATH>。
        text = UserPathRegex().Replace(text, "\u0001USERPATH\u0001");
        text = AbsolutePathRegex().Replace(text, PathPlaceholder);
        return text.Replace("\u0001USERPATH\u0001", UserPathPlaceholder, StringComparison.Ordinal);
    }

    private static string ReplaceIgnoreCase(string input, string search, string replacement)
    {
        var index = 0;
        var builder = new StringBuilder(input.Length);
        while (index < input.Length)
        {
            var found = input.IndexOf(search, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                builder.Append(input, index, input.Length - index);
                break;
            }

            builder.Append(input, index, found - index);
            builder.Append(replacement);
            index = found + search.Length;
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"(?i)\bAuthorization\s*[:=]\s*\S+", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+\S+", RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{32,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexSecretRegex();

    [GeneratedRegex(@"(?i)(https?://)[^/\s:@]+:[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialRegex();

    /// <summary>
    /// 只替换查询串里的敏感参数值。<c>access_token</c> 等长名字写在 <c>token</c> / <c>key</c> 前面，
    /// 避免被短名字截断。参数名本身保留。
    /// </summary>
    [GeneratedRegex(
        @"(?i)([?&](?:access_token|refresh_token|api_key|apikey|password|passwd|signature|secret|token|auth|pwd|sig|key)=)[^&#\s""'<>)]*",
        RegexOptions.CultureInvariant)]
    private static partial Regex UrlQuerySecretRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    /// <summary>
    /// 用户目录只替换一层目录名。目录名可以含空格，但必须在下一个斜杠处停住；
    /// 后面没有斜杠时只吃到空白，避免把同一行后半段正文一起吞掉。
    /// </summary>
    [GeneratedRegex(@"(?i)[A-Za-z]:[/\\]Users[/\\](?:[^/\\]+(?=[/\\])|[^/\\\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UserPathRegex();

    [GeneratedRegex(@"(?i)(?<![A-Za-z])[A-Za-z]:[/\\][^\s""'<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex AbsolutePathRegex();
}
