namespace Luna.Services.Tools;

/// <summary>
/// 工具下发选择：核心工具 + 会话已解锁组 + 根据当前输入自动命中的组。
/// <see cref="OpenAiService"/> 与实际请求共用同一套选择逻辑，避免上下文预算估算与真实下发不一致。
/// </summary>
public static class ToolSelection
{
    public static HashSet<string> ResolveGroups(AiRequestOptions options, string? queryText)
    {
        var activeGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.ActiveToolGroups is not null)
        {
            foreach (var group in options.ActiveToolGroups)
                activeGroups.Add(group);
        }

        foreach (var group in ToolGroups.MatchGroups(queryText))
            activeGroups.Add(group);

        return activeGroups;
    }

    public static List<ITool> SelectEnabled(ToolRegistry registry, AiRequestOptions options, string? queryText)
    {
        if (!options.IncludeTools)
            return [];

        var activeGroups = ResolveGroups(options, queryText);
        return registry.GetEnabledTools()
            .Where(tool => ToolGroups.ShouldInclude(tool.Name, activeGroups))
            .ToList();
    }
}
