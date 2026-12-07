using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace AgentCue.Core.Config;

public sealed class RulesConfig
{
    [JsonPropertyName("HttpPort")]
    public int HttpPort { get; set; } = 18923;

    [JsonPropertyName("AuthToken")]
    public string AuthToken { get; set; } = string.Empty;

    [JsonPropertyName("DebounceMilliseconds")]
    public int DebounceMilliseconds { get; set; } = 3000;

    [JsonPropertyName("EnableDiagnosticsLog")]
    public bool EnableDiagnosticsLog { get; set; } = true;

    /// <summary>
    /// 界面语言。<c>auto</c>（跟随系统）、<c>zh-CN</c>、<c>en-US</c>。
    /// 旧配置文件缺少该字段时按 <c>auto</c> 处理，保证向后兼容。
    /// </summary>
    [JsonPropertyName("Language")]
    public string Language { get; set; } = "auto";

    [JsonPropertyName("NotificationKeywords")]
    public List<string> NotificationKeywords { get; set; } = new()
    {
        "gemini",
        "chatgpt",
        "openai",
        "claude",
        "deepseek",
        "workbuddy",
        "cursor",
        "codex",
        "kimi",
        "qwen",
        "doubao",
        "perplexity",
        "poe"
    };

    public static RulesConfig CreateDefault()
    {
        return new RulesConfig
        {
            AuthToken = CreateAuthToken()
        };
    }

    public static string CreateAuthToken()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
}
