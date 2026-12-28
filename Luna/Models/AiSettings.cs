using System.Text.Json.Serialization;

namespace Luna.Models;

/// <summary>
/// AI 与应用设置模型（提供商、密钥、采样参数、字体、快捷键、代理、工具开关、输出目录），并包含 OpenAI 兼容的请求/响应 DTO
/// </summary>
public class AiSettings
{
    public const string DefaultProvider = "";
    public const string DefaultBaseUrl = "";
    public const string DefaultModel = "";
    public const int DefaultMaxTokens = 8192;

    /// <summary>旧版本的默认输出上限；加载配置时若仍为该值，自动迁移到新的默认值。</summary>
    public const int LegacyDefaultMaxTokens = 4096;

    /// <summary>上下文窗口覆盖值；0 表示按模型名称自动推断。</summary>
    public const int DefaultContextWindowTokens = 0;

    /// <summary>压缩时原样保留的最近对话轮数（包含当前轮）。</summary>
    public const int DefaultContextRecentTurns = 4;
    public const double DefaultTemperature = 1.0;
    public const double DefaultTopP = 0.9;
    public const double DefaultFrequencyPenalty = 0.1;
    public const double DefaultPresencePenalty = 0.2;
    public const string DefaultNickname = "Luna";
    public const string DefaultUserName = "主人";
    public const string DefaultResponseLanguage = "auto";
    public const string DefaultFontFamily = "";
    public const string DefaultHotkey = "Ctrl + Alt + Y";
    public const string DefaultProxyType = "none"; // none / http / socks4 / socks5
    public const string DefaultUiLanguage = "zh"; // zh / en
    public const string DefaultStartupMode = "none"; // none / user / admin
    public const bool DefaultDiaryEnabled = true;

    /// <summary>提供商标识（deepseek / moonshot / zhipu / qwen / custom）。</summary>
    public string Provider { get; set; } = DefaultProvider;

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>DPAPI 加密后的 API Key（Base64），持久化字段。</summary>
    public string ApiKeyProtected { get; set; } = string.Empty;

    /// <summary>是否已向用户展示过“数据将发送至所配置 AI 提供商”的提示。</summary>
    public bool PrivacyNoticeShown { get; set; }

    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string Model { get; set; } = DefaultModel;

    /// <summary>
    /// 后台任务专用模型（会话标题、轮次摘要、日记、每日早报等）。
    /// 留空时与主聊天模型相同。
    /// </summary>
    public string BackgroundModel { get; set; } = string.Empty;

    /// <summary>后台任务实际使用的模型：未配置后台模型时回退到主模型。</summary>
    [JsonIgnore]
    public string EffectiveBackgroundModel =>
        string.IsNullOrWhiteSpace(BackgroundModel) ? Model : BackgroundModel;

    public int MaxTokens { get; set; } = DefaultMaxTokens;

    /// <summary>
    /// 模型上下文窗口（token）。0 表示自动识别；识别不准确时可由用户手动填写。
    /// 上下文压缩阈值根据该值、<see cref="MaxTokens"/> 输出预留与安全余量动态计算。
    /// </summary>
    public int ContextWindowTokens { get; set; } = DefaultContextWindowTokens;

    /// <summary>发生上下文压缩时，最多原样保留的最近对话轮数（包含当前轮）；预算不足时会用摘要覆盖更多轮次。</summary>
    public int ContextRecentTurns { get; set; } = DefaultContextRecentTurns;

    public double Temperature { get; set; } = DefaultTemperature;
    public double TopP { get; set; } = DefaultTopP;
    public double FrequencyPenalty { get; set; } = DefaultFrequencyPenalty;
    public double PresencePenalty { get; set; } = DefaultPresencePenalty;
    public bool DeepThinking { get; set; } = false;
    public string ResponseLanguage { get; set; } = DefaultResponseLanguage;
    public string SystemPrompt { get; set; } = DefaultPrompts.PersonalityPrompt;
    public string Nickname { get; set; } = DefaultNickname;
    public string UserName { get; set; } = DefaultUserName;

    // ===== 通用 =====
    public string FontFamily { get; set; } = DefaultFontFamily;
    public string Hotkey { get; set; } = DefaultHotkey;

    /// <summary>界面语言（zh / en）。当前仅保存选择，本地化资源尚未提供。</summary>
    public string UiLanguage { get; set; } = DefaultUiLanguage;

    /// <summary>开机自启动模式（none / user / admin）。</summary>
    public string StartupMode { get; set; } = DefaultStartupMode;

    public string ProxyType { get; set; } = DefaultProxyType;
    public string ProxyServer { get; set; } = string.Empty;
    public int ProxyPort { get; set; }
    public string ProxyUsername { get; set; } = string.Empty;

    [JsonIgnore]
    public string ProxyPassword { get; set; } = string.Empty;

    /// <summary>DPAPI 加密后的代理密码（Base64），持久化字段。</summary>
    public string ProxyPasswordProtected { get; set; } = string.Empty;

    [JsonIgnore]
    public string TavilyApiKey { get; set; } = string.Empty;

    /// <summary>DPAPI 加密后的 Tavily API Key（Base64），持久化字段。</summary>
    public string TavilyApiKeyProtected { get; set; } = string.Empty;

    /// <summary>各工具的启用状态（工具 Id → 是否启用）。未记录时默认启用。</summary>
    public Dictionary<string, bool> ToolStates { get; set; } = new();

    /// <summary>默认输出目录：空，表示不授权任何写入。</summary>
    public const string DefaultOutputDirectory = "";

    /// <summary>允许写入文件工具（write_file）落盘的输出目录；为空表示不授权任何写入，工具将拒绝执行。</summary>
    public string OutputDirectory { get; set; } = DefaultOutputDirectory;

    /// <summary>是否启用日记本：关闭后不再自动整理日记，但轮次关键词与摘要照常生成。</summary>
    public bool DiaryEnabled { get; set; } = DefaultDiaryEnabled;

    /// <summary>
    /// 完全访问模式：解除文件写入目录、扩展名与代码/命令执行黑名单限制。
    /// 默认关闭；关闭时恢复所有安全限制。
    /// </summary>
    public bool FullAccessEnabled { get; set; }
}

public class ChatCompletionRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<ChatCompletionMessage> Messages { get; set; } = [];

    [JsonPropertyName("stream")]
    public bool Stream { get; set; }
}

public class ChatCompletionMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("reasoning_content")]
    public string? ReasoningContent { get; set; }
}

public class ChatCompletionResponse
{
    [JsonPropertyName("choices")]
    public List<Choice> Choices { get; set; } = [];
}

public class Choice
{
    [JsonPropertyName("message")]
    public ChatCompletionMessage? Message { get; set; }

    [JsonPropertyName("delta")]
    public ChatCompletionMessage? Delta { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}