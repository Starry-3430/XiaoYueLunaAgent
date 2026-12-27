using System.Text;
using Luna.Models;
using Luna.Services.Tools;

namespace Luna.Services;

/// <summary>
/// 轻量 token 估算器：不依赖特定模型的 tokenizer，按字符类型做保守估算。
/// 中文偏保守按约 1.2 token/字计，ASCII 按约 3.3 字符/token 计，图片按固定成本计。
/// 只用于上下文预算与压缩触发，不用于计费。
/// </summary>
public static class ContextTokenEstimator
{
    /// <summary>每条消息的角色/分隔符等固定开销。</summary>
    public const int PerMessageOverheadTokens = 4;

    /// <summary>单张图片的估算开销（与分辨率无关的保守值）。</summary>
    public const int PerImageTokens = 1000;

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        double tokens = 0;
        foreach (var rune in text.EnumerateRunes())
            tokens += Weight(rune.Value);

        return (int)Math.Ceiling(tokens);
    }

    public static int EstimateMessage(ChatMessage message, string? contentOverride = null, string? reasoningOverride = null)
    {
        var tokens = PerMessageOverheadTokens + 3; // role + message boundary

        var content = contentOverride ?? message.Content;
        if (!string.IsNullOrEmpty(content))
            tokens += EstimateText(content);

        var reasoning = reasoningOverride ?? message.Reasoning;
        if (!string.IsNullOrEmpty(reasoning))
            tokens += EstimateText(reasoning);

        tokens += message.Images.Count * PerImageTokens;

        foreach (var toolCall in message.ToolCalls)
        {
            tokens += 8; // id / type / function wrapper
            tokens += EstimateText(toolCall.ToolName);
            tokens += EstimateText(toolCall.ArgumentsJson);
        }

        if (!string.IsNullOrEmpty(message.ToolCallId))
            tokens += 4;

        return tokens;
    }

    public static int EstimateMessages(IEnumerable<ChatMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
            total += EstimateMessage(message);
        return total;
    }

    public static int EstimateToolSchema(IEnumerable<ITool> tools)
    {
        var total = 0;
        foreach (var tool in tools)
        {
            total += 20;
            total += EstimateText(tool.Name);
            total += EstimateText(tool.Description);
            total += EstimateText(tool.ParametersSchema.GetRawText());
        }
        return total;
    }

    private static double Weight(int codePoint)
    {
        if (codePoint < 0x80)
            return 0.3; // ASCII / JSON 约 3.3 字符一个 token

        if (codePoint >= 0x1F000)
            return 2.0; // emoji 等补充平面字符

        if (IsCjk(codePoint))
            return 1.2;

        return 0.6; // 其他语言字符
    }

    private static bool IsCjk(int codePoint) =>
        (codePoint >= 0x2E80 && codePoint <= 0xA4CF) ||
        (codePoint >= 0xAC00 && codePoint <= 0xD7AF) ||
        (codePoint >= 0xF900 && codePoint <= 0xFAFF) ||
        (codePoint >= 0xFE30 && codePoint <= 0xFE4F) ||
        (codePoint >= 0xFF00 && codePoint <= 0xFFEF) ||
        (codePoint >= 0x20000 && codePoint <= 0x2FA1F);
}
