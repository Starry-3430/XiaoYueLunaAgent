using System.Text;

namespace Luna.Services;

/// <summary>
/// 单次扫描的占位符替换：插入的文本不会被再次当作模板解析，
/// 避免对话/摘要内容里恰好包含 "{conversation}" 之类的占位符时被二次替换。
/// </summary>
public static class PromptTemplate
{
    public static string Format(string template,
        IReadOnlyDictionary<string, string> values)
    {
        if (string.IsNullOrEmpty(template) || values.Count == 0)
            return template;

        var keys = values.Keys.Where(k => k.Length > 0).OrderByDescending(k => k.Length).ToList();
        var sb = new StringBuilder(template.Length + 256);

        var index = 0;
        while (index < template.Length)
        {
            if (template[index] == '{')
            {
                var matched = false;
                foreach (var key in keys)
                {
                    if (template.AsSpan(index).StartsWith(key.AsSpan(), StringComparison.Ordinal))
                    {
                        sb.Append(values[key]);
                        index += key.Length;
                        matched = true;
                        break;
                    }
                }

                if (matched) continue;
            }

            sb.Append(template[index]);
            index++;
        }

        return sb.ToString();
    }
}
