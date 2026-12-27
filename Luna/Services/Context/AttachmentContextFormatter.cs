using System.Text;

namespace Luna.Services;

/// <summary>
/// 附件 system 消息的 API 侧降级：数据库保留完整内容，发给模型时只带有限正文，
/// 并在末尾列出原始路径供按需读取。集中在这里，避免上下文估算与真实请求使用不同口径。
/// </summary>
public static class AttachmentContextFormatter
{
    /// <summary>附件注入 system 消息的识别标记（由 ChatGenerationService.BuildAttachmentContext 生成）。</summary>
    public const string Marker = "用户上传了以下附件";

    /// <summary>附件原始路径行前缀。</summary>
    public const string PathPrefix = "原始路径：";

    /// <summary>发给 API 时附件上下文最多保留的字符数，完整内容仍保留在数据库中。</summary>
    public const int MaxRequestChars = 3000;

    public static bool IsAttachmentContext(string? content) =>
        !string.IsNullOrEmpty(content) && content.Contains(Marker, StringComparison.Ordinal);

    public static string TruncateForRequest(string content, int maxChars = MaxRequestChars)
    {
        if (content.Length <= maxChars)
            return content;

        var paths = ExtractPaths(content);
        var sb = new StringBuilder(content[..Math.Max(0, maxChars)]);

        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine($"[附件内容过长，已折叠其余 {content.Length - maxChars} 个字符。]");

        if (paths.Count > 0)
        {
            sb.AppendLine("【附件原始路径】");
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"- {path}");

            sb.AppendLine("如需更多细节，可调用 read_file 读取上述原始路径；" +
                          "PDF、Word、Excel、PPT 等文档会自动转换为 Markdown；" +
                          "大文件可用 keyword 或 start_line/end_line 分段读取。");
        }
        else
        {
            sb.AppendLine("如需更多细节，请依靠用户的后续提问。");
        }

        return sb.ToString();
    }

    /// <summary>从附件 system 内容中提取所有“原始路径：...”行。</summary>
    public static List<string> ExtractPaths(string content)
    {
        var paths = new List<string>();

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith(PathPrefix, StringComparison.Ordinal))
                continue;

            var path = line[PathPrefix.Length..].Trim();
            if (path.Length > 0)
                paths.Add(path);
        }

        return paths;
    }
}
