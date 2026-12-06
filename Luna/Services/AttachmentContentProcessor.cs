using System.Text;

namespace Luna.Services;

/// <summary>
/// 附件内容的 Token 预算与智能截断。
/// Token 数采用估算（中文按 1.5 字/token、其余按 4 字符/token），不追求精确，仅用于判断“是否过大”。
/// </summary>
public static class AttachmentContentProcessor
{
    /// <summary>单个附件的最大 Token 预算。</summary>
    public const int DefaultMaxTokens = 4000;

    /// <summary>
    /// 附件正文写入数据库（会话 system 消息、Attachments.ConvertedMarkdown）时的硬上限（字符）。
    /// 发给模型的附件正文本来就会截到 3000 字符，完整文件始终保存在 blob 与原始路径中，
    /// 因此没有必要把整份文档长期留在 SQLite 里——一份 30 MB 的 CSV 会膨胀到近 40 MB，
    /// 且被存两份，直接拖慢启动校验、会话加载与每日备份。
    /// </summary>
    public const int MaxStoredChars = 60_000;

    /// <summary>
    /// 写入存储前收缩附件正文：超过 <paramref name="maxChars"/> 时只保留开头，
    /// 并在末尾说明完整内容可从原始路径读取。返回值长度不会超过上限，可安全重复调用。
    /// </summary>
    public static string ClampForStorage(string? markdown, int maxChars = MaxStoredChars)
    {
        if (string.IsNullOrEmpty(markdown) || markdown.Length <= maxChars) return markdown ?? string.Empty;
        if (maxChars <= 0) return string.Empty;

        var notice = $"\n\n> （附件内容过长，已保留前 {maxChars:N0} 个字符，其余部分省略；完整文件可按原始路径读取。）";
        var keep = Math.Max(1, maxChars - notice.Length);
        var cut = markdown.LastIndexOf('\n', Math.Min(keep - 1, markdown.Length - 1));
        if (cut < keep / 2) cut = keep;

        var sb = new StringBuilder(cut + notice.Length);
        sb.Append(markdown, 0, cut);
        sb.Append(notice);
        return sb.ToString();
    }

    /// <summary>估算文本的 Token 数（中文与其它字符分开计算）。</summary>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var chinese = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) chinese++;
            else other++;
        }
        return (int)(chinese / 1.5 + other / 4.0);
    }

    /// <summary>内容是否超过 Token 预算。</summary>
    public static bool IsOverLimit(string? markdown, int maxTokens = DefaultMaxTokens)
        => EstimateTokens(markdown) > maxTokens;

    /// <summary>
    /// 智能截断：优先保留标题、表格（表头 + 少量数据行）与关键段落，其余按预算截断，
    /// 末尾附加截断说明。用于在超长文档时节省 Token。
    /// </summary>
    public static string Truncate(string? markdown, int maxTokens = DefaultMaxTokens)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown ?? string.Empty;
        if (EstimateTokens(markdown) <= maxTokens) return markdown;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');

        var priority = new List<string>();   // 标题 + 表格摘要（保持原顺序）
        var paragraphs = new List<string>(); // 普通段落
        var currentPara = new StringBuilder();
        var inTable = false;
        var tableRows = 0;

        void FlushParagraph()
        {
            if (currentPara.Length == 0) return;
            paragraphs.Add(currentPara.ToString().Trim());
            currentPara.Clear();
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith('#'))
            {
                FlushParagraph();
                inTable = false;
                tableRows = 0;
                priority.Add(line);
            }
            else if (line.Contains('|'))
            {
                FlushParagraph();
                if (!inTable)
                {
                    inTable = true;
                    tableRows = 0;
                }
                tableRows++;
                // 表格只保留表头与少量数据行，避免超长表格占满预算
                if (tableRows <= 8) priority.Add(line);
            }
            else
            {
                inTable = false;
                if (string.IsNullOrWhiteSpace(line))
                    FlushParagraph();
                else
                    currentPara.AppendLine(line);
            }
        }
        FlushParagraph();

        const string notice = "> （内容较长，已智能截断，仅保留标题、表格与关键段落。如需完整内容，可选择继续导入整个文件。）";
        var reserve = EstimateTokens(notice) + 2;
        var bodyLimit = Math.Max(1, maxTokens - reserve);

        var sb = new StringBuilder();

        // 先在主体预算的 85% 内保留标题与表格摘要
        var priorityLimit = Math.Max(1, (int)(bodyLimit * 0.85));
        foreach (var line in priority)
        {
            var candidate = sb.ToString() + line + "\n";
            if (EstimateTokens(candidate) > priorityLimit) break;
            sb.AppendLine(line);
        }

        // 在剩余预算内按顺序补充段落
        foreach (var paragraph in paragraphs)
        {
            var candidate = sb.ToString() + "\n" + paragraph + "\n";
            if (EstimateTokens(candidate) > bodyLimit) break;
            sb.AppendLine();
            sb.AppendLine(paragraph);
        }

        sb.AppendLine();
        sb.AppendLine(notice);
        return sb.ToString().TrimEnd();
    }
}
