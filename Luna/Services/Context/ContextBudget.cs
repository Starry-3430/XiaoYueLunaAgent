using System.Text.RegularExpressions;
using Luna.Models;

namespace Luna.Services;

/// <summary>上下文压力等级：按“估算 token / 可用预算”的比例划分。</summary>
public enum ContextPressureLevel
{
    /// <summary>低于 65%，正常组装，不触发压缩。</summary>
    Normal = 0,

    /// <summary>65% ~ 80%，清理冗余消息并准备更新会话摘要。</summary>
    Warning = 1,

    /// <summary>超过 80%，触发历史压缩：摘要 + 近期原始对话。</summary>
    Compression = 2,
}

/// <summary>一次请求可用上下文预算的组成。</summary>
public sealed record ContextBudget(
    int ContextWindowTokens,
    int OutputReserveTokens,
    int SafetyMarginTokens,
    int UsableTokens)
{
    public const double WarningRatio = 0.65;
    public const double CompressionRatio = 0.80;

    public int WarningThresholdTokens => (int)Math.Floor(UsableTokens * WarningRatio);
    public int CompressionThresholdTokens => (int)Math.Floor(UsableTokens * CompressionRatio);

    public ContextPressureLevel GetLevel(int estimatedTokens)
    {
        if (estimatedTokens >= CompressionThresholdTokens)
            return ContextPressureLevel.Compression;
        if (estimatedTokens >= WarningThresholdTokens)
            return ContextPressureLevel.Warning;
        return ContextPressureLevel.Normal;
    }
}

/// <summary>根据模型上下文容量、输出预留和安全余量计算动态预算。</summary>
public static class ContextBudgets
{
    /// <summary>
    /// 为某个模型创建预算。<paramref name="model"/> 为空时使用当前主模型；
    /// <paramref name="maxOutputTokens"/> 为空时使用设置中的 MaxTokens。
    /// </summary>
    public static ContextBudget Create(AiSettings settings, string? model = null, int? maxOutputTokens = null)
    {
        var window = ResolveWindowTokens(settings, model);

        // 输出预留：给本轮回复留出空间，最多占窗口一半，避免小窗口模型没有输入余量。
        var reserve = ClampOutputTokens(window, maxOutputTokens ?? settings.MaxTokens);

        // 固定安全余量，用于抵消估算误差、工具 schema 变化和协议开销。
        var margin = Math.Max(256, (int)(window * 0.02));
        var usable = Math.Max(1024, window - reserve - margin);

        return new ContextBudget(window, reserve, margin, usable);
    }

    /// <summary>取得模型实际使用的上下文窗口（含用户覆盖与最小窗口保护）。</summary>
    public static int ResolveWindowTokens(AiSettings settings, string? model = null)
    {
        var modelName = string.IsNullOrWhiteSpace(model) ? settings.Model : model;
        var window = settings.ContextWindowTokens > 0
            ? settings.ContextWindowTokens
            : ModelContextWindowResolver.Resolve(modelName);
        return Math.Max(window, 4096);
    }

    /// <summary>
    /// 请求里实际发送的 max_tokens 必须与预算中预留的输出空间一致，
    /// 否则用户把 MaxTokens 设得接近窗口上限时，输入 + 输出仍可能超过模型上下文。
    /// </summary>
    public static int ClampOutputTokens(AiSettings settings, string? model, int? maxOutputTokens)
        => ClampOutputTokens(ResolveWindowTokens(settings, model), maxOutputTokens ?? settings.MaxTokens);

    private static int ClampOutputTokens(int window, int requestedOutput)
    {
        var maxReserve = Math.Max(512, window / 2);
        return Math.Clamp(requestedOutput, 512, maxReserve);
    }
}

/// <summary>按模型名称推断上下文窗口；用户可在设置中通过 ContextWindowTokens 覆盖。</summary>
public static class ModelContextWindowResolver
{
    private const int FallbackWindow = 32768;

    private static readonly Regex SizeSuffixRegex = new(
        @"(?:^|[-_/])(\d{1,4})k(?:$|[-_/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int Resolve(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return FallbackWindow;

        var lower = model.Trim().ToLowerInvariant();

        // moonshot-v1-8k / 32k / 128k 等模型名直接带窗口后缀，优先采用。
        var match = SizeSuffixRegex.Match(lower);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var k) && k > 0)
            return Math.Max(4096, k * 1024);

        if (lower.Contains("deepseek"))
            return 131072;

        if (lower.Contains("gpt-4.1") || lower.Contains("gpt-4o") || lower.Contains("gpt-5") ||
            lower.StartsWith("o1") || lower.StartsWith("o3") || lower.StartsWith("o4"))
            return 128000;

        if (lower.Contains("claude"))
            return 200000;

        if (lower.Contains("kimi") || lower.Contains("moonshot"))
            return 131072;

        // 对无法确认的老模型保守估计，用户可通过设置覆盖。
        if (lower.Contains("qwen") || lower.Contains("glm") || lower.Contains("zhipu"))
            return 32768;

        return FallbackWindow;
    }
}
