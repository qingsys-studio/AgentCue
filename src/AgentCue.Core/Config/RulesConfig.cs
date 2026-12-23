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

    /// <summary>
    /// 配置结构版本。旧 <c>rules.json</c> 不含该字段时保持默认值 1，不改写用户已有设置。
    /// </summary>
    [JsonPropertyName("SchemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// 首次安装的 3 步引导是否已经完成。旧配置缺少该字段时视为尚未完成。
    /// </summary>
    [JsonPropertyName("OnboardingCompleted")]
    public bool OnboardingCompleted { get; set; }

    /// <summary>
    /// 用户是否勾选过"浏览器扩展安装引导 → 下次不再自动弹出"。
    /// 旧配置缺少该字段时为 <c>false</c>，即首次升级后会看到一次引导。
    /// </summary>
    [JsonPropertyName("BrowserExtensionGuideDismissed")]
    public bool BrowserExtensionGuideDismissed { get; set; }

    /// <summary>
    /// 台账统一反馈接口。空字符串表示尚未配置，客户端只提供脱敏预览与复制，不发起请求。
    /// </summary>
    [JsonPropertyName("FeedbackEndpoint")]
    public string FeedbackEndpoint { get; set; } = string.Empty;

    /// <summary>
    /// 静态更新清单 <c>latest.json</c> 的地址。空字符串表示不检查更新。
    /// </summary>
    [JsonPropertyName("UpdateManifestUrl")]
    public string UpdateManifestUrl { get; set; } = string.Empty;

    /// <summary>启动后是否静默检查一次更新。旧配置缺少该字段时视为开启。</summary>
    [JsonPropertyName("CheckUpdatesOnStartup")]
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// 灵动岛自定义横坐标（DIP）。<c>null</c> 表示仍使用主屏顶部居中，
    /// 序列化时省略，旧的 <c>rules.json</c> 不受影响。
    /// </summary>
    [JsonPropertyName("WindowLeft")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WindowLeft { get; set; }

    /// <summary>灵动岛自定义纵坐标（DIP）。<c>null</c> 表示主屏顶部居中。</summary>
    [JsonPropertyName("WindowTop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WindowTop { get; set; }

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
        "poe",
        "antigravity"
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
