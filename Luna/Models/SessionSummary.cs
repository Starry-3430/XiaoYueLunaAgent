namespace Luna.Models;

/// <summary>
/// 会话级结构化摘要（上下文压缩层）。每生成一版都会保留一条记录，便于追溯摘要来源。
/// 摘要只用于组装模型上下文，不替代完整的历史消息。
/// </summary>
public class SessionSummary
{
    public long Id { get; set; }
    public string SessionId { get; set; } = string.Empty;

    /// <summary>同一会话内递增的摘要版本号（从 1 开始）。</summary>
    public int Version { get; set; }

    /// <summary>规范化后的结构化 JSON（snake_case 字段，见 <c>DefaultPrompts.SessionSummaryPrompt</c>）。</summary>
    public string SummaryJson { get; set; } = string.Empty;

    /// <summary>摘要覆盖的第一个轮次 TurnId。</summary>
    public string? CoveredFromTurnId { get; set; }

    /// <summary>摘要覆盖的最后一个轮次 TurnId。</summary>
    public string? CoveredToTurnId { get; set; }

    public long? CoveredFromMessageId { get; set; }
    public long? CoveredToMessageId { get; set; }

    /// <summary>生成该摘要时使用的原始消息 Id 列表（JSON 数组）。</summary>
    public string SourceMessageIds { get; set; } = "[]";

    /// <summary>摘要覆盖的轮次数。</summary>
    public int CoveredTurnCount { get; set; }

    public int? TokenCount { get; set; }
    public string? Model { get; set; }

    /// <summary>生成方式：full（从原始消息完整重建）/ incremental（在旧摘要上增量合并）/ chunk（分段首次构建）。</summary>
    public string? BuildMode { get; set; }

    /// <summary>历史分支发生变化导致摘要失效时置为 1；失效记录仍保留用于审计。</summary>
    public bool IsInvalidated { get; set; }

    public string? InvalidatedAtUtc { get; set; }
    public string CreatedAtUtc { get; set; } = string.Empty;
}
