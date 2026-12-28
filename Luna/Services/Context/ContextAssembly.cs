using Luna.Models;

namespace Luna.Services;

/// <summary>一次上下文组装的统计信息，用于日志、诊断与界面展示。</summary>
public sealed record ContextUsage(
    int EstimatedTokens,
    int SystemPromptTokens,
    int ToolSchemaTokens,
    int SummaryTokens,
    int HistoryTokens,
    int RuntimeReservedTokens,
    int ContextWindowTokens,
    int OutputReserveTokens,
    int UsableBudgetTokens,
    int WarningThresholdTokens,
    int CompressionThresholdTokens,
    ContextPressureLevel TriggerLevel,
    ContextPressureLevel FinalLevel,
    int ActiveTurnCount,
    int RecentTurnCount,
    bool SummaryInjected,
    bool RedundantContentTrimmed,
    bool FallbackWithoutSummary)
{
    /// <summary>最终请求估算占用 / 可用预算。</summary>
    public double Utilization => UsableBudgetTokens > 0
        ? (double)EstimatedTokens / UsableBudgetTokens
        : 0;

    public string CompactText =>
        $"{EstimatedTokens:n0} / {UsableBudgetTokens:n0} ({(Utilization * 100):0}%)";
}

/// <summary>组装后的模型上下文：系统提示词与本次要发送的消息（含摘要消息）。</summary>
public sealed record ContextAssembly(
    IReadOnlyList<ChatMessage> Messages,
    string SystemPrompt,
    ContextUsage Usage);
