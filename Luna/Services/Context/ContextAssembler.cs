using System.Text.Encodings.Web;
using System.Text.Json;
using Luna.Models;
using Luna.Services.Tools;
using Microsoft.Extensions.Logging;

namespace Luna.Services;

/// <summary>
/// 把“完整历史记录”与“本次发送给模型的上下文”彻底分离。
/// 上下文按四层动态组装：系统提示词、会话摘要、最近原始对话、当前轮；
/// 根据估算 token 占可用预算的比例分三级处理：正常 / 预警 / 压缩。
/// 历史消息永远不会在这里被删除或修改，这里只生成一次性的发送投影。
/// </summary>
public sealed class ContextAssembler
{
    private const string SummaryTurnId = "__session_summary__";
    private const int OldToolResultChars = 1200;
    private const int OldAttachmentChars = 800;
    private const int ToolArgumentPreviewChars = 200;

    private static readonly JsonSerializerOptions ToolArgumentPreviewJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>压缩上下文时同步等待摘要的上限；超时后本次退回裁剪原始历史，避免长时间卡住回复。</summary>
    private static readonly TimeSpan SummarySyncTimeout = TimeSpan.FromSeconds(60);

    private readonly AiSettings _settings;
    private readonly SystemPromptBuilder _systemPromptBuilder;
    private readonly ToolRegistry _toolRegistry;
    private readonly SessionSummaryService _sessionSummaryService;
    private readonly ILogger<ContextAssembler> _logger;

    public ContextAssembler(AiSettings settings, SystemPromptBuilder systemPromptBuilder,
        ToolRegistry toolRegistry, SessionSummaryService sessionSummaryService,
        ILogger<ContextAssembler> logger)
    {
        _settings = settings;
        _systemPromptBuilder = systemPromptBuilder;
        _toolRegistry = toolRegistry;
        _sessionSummaryService = sessionSummaryService;
        _logger = logger;
    }

    public async Task<ContextAssembly> AssembleAsync(string sessionId, IReadOnlyList<ChatMessage> history,
        AiRequestOptions options, CancellationToken ct = default)
    {
        var active = PrepareActiveMessages(history);
        var queryText = active.LastOrDefault(m => m.Role == "user")?.Content;

        // 第 1 层：系统提示词（人格 + 规则 + 环境 + 相关长期事实 + 语言偏好），不参与压缩。
        var systemPrompt = await _systemPromptBuilder.BuildAsync(options, queryText, ct);
        var systemTokens = ContextTokenEstimator.EstimateText(systemPrompt);

        var tools = ToolSelection.SelectEnabled(_toolRegistry, options, queryText);
        var toolTokens = ContextTokenEstimator.EstimateToolSchema(tools);

        var budget = ContextBudgets.Create(_settings, null, options.MaxTokens);
        var turns = GroupTurns(active);
        var activeTurnCount = turns.Count;
        var historyTokens = EstimateHistoryTokens(active);
        // 工具轮结束时 OpenAiService 会临时追加一张截图（不在历史消息里）；
        // 预算里必须提前为它留出空间，否则请求仍可能超限。
        var runtimeReservedTokens = EstimateRuntimeScreenshotReserveTokens(active);
        var triggerLevel = budget.GetLevel(systemTokens + toolTokens + historyTokens + runtimeReservedTokens);

        if (systemTokens + toolTokens >= budget.UsableTokens)
        {
            _logger.LogWarning(
                "系统提示词与工具定义估算占用 {BaseTokens} tokens，已超过可用上下文预算 {UsableTokens}（窗口 {WindowTokens}）；请检查提示词或调大上下文窗口。",
                systemTokens + toolTokens, budget.UsableTokens, budget.ContextWindowTokens);
        }

        if (triggerLevel == ContextPressureLevel.Normal)
        {
            var normalUsage = CreateUsage(active, budget, systemTokens, toolTokens, runtimeReservedTokens,
                triggerLevel, activeTurnCount, activeTurnCount, summaryInjected: false,
                redundantTrimmed: false, fallbackWithoutSummary: false);
            LogUsage(normalUsage, sessionId);
            return new ContextAssembly(active, systemPrompt, normalUsage);
        }

        if (triggerLevel == ContextPressureLevel.Warning)
        {
            // 预警：清理冗余内容，并在后台检查/更新会话摘要，为后续压缩做准备。
            _sessionSummaryService.TriggerIfNeeded(sessionId, force: true);

            var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: false);
            var trimmed = Flatten(trimmedTurns);
            var trimmedTokens = systemTokens + toolTokens + EstimateHistoryTokens(trimmed) + runtimeReservedTokens;
            var finalLevel = budget.GetLevel(trimmedTokens);

            if (finalLevel != ContextPressureLevel.Compression)
            {
                var warningUsage = CreateUsage(trimmed, budget, systemTokens, toolTokens, runtimeReservedTokens,
                    triggerLevel, activeTurnCount, activeTurnCount, summaryInjected: false,
                    redundantTrimmed: true, fallbackWithoutSummary: false);
                LogUsage(warningUsage, sessionId);
                return new ContextAssembly(trimmed, systemPrompt, warningUsage);
            }
        }

        // 第 3 级：历史压缩。先按设置的近期窗口确保摘要覆盖较早轮次；
        // 如果仍然放不下，再按需把部分近期轮次也纳入摘要。
        var recentLimit = Math.Clamp(_settings.ContextRecentTurns, 1, 32);
        var summary = await EnsureSummaryAsync(sessionId, recentLimit, ct);

        var available = Math.Max(0, budget.UsableTokens - systemTokens - toolTokens - runtimeReservedTokens);
        // 压缩后的目标占用：尽量降到预警线（65%）以下，给下一轮留出余量，
        // 避免压缩后仍停留在 80% 以上、每一轮都重复触发压缩。
        var compressionTarget = Math.Max(0,
            budget.WarningThresholdTokens - systemTokens - toolTokens - runtimeReservedTokens);

        var candidate = compressionTarget > 0
            ? TryCompress(turns, summary, compressionTarget, recentLimit, GetMinimumRecentKeep(turns, summary))
            : null;
        var redundantTrimmed = false;
        var fallbackWithoutSummary = false;

        if (candidate is null && compressionTarget > 0)
        {
            // 目标预算下放不下时，先清理冗余内容再试。
            var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
            candidate = TryCompress(trimmedTurns, summary, compressionTarget, recentLimit,
                GetMinimumRecentKeep(trimmedTurns, summary));
            if (candidate is not null)
            {
                turns = trimmedTurns;
                redundantTrimmed = true;
                activeTurnCount = turns.Count;
            }
        }

        if (candidate is null && turns.Count > 1)
        {
            // 摘要默认只覆盖近期窗口之前的内容；如果这样仍放不下，
            // 扩展摘要覆盖范围（把部分近期轮次也纳入摘要），再重新尝试压缩。
            var minimumKeep = GetMinimumRecentKeep(turns, summary);
            if (minimumKeep > 1)
            {
                var extended = await EnsureSummaryAsync(sessionId, keepRecentTurns: 1, ct);

                if (extended is not null)
                {
                    summary = extended;

                    candidate = compressionTarget > 0
                        ? TryCompress(turns, summary, compressionTarget, recentLimit,
                            GetMinimumRecentKeep(turns, summary))
                        : null;

                    if (candidate is null && compressionTarget > 0)
                    {
                        var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
                        candidate = TryCompress(trimmedTurns, summary, compressionTarget, recentLimit,
                            GetMinimumRecentKeep(trimmedTurns, summary));
                        if (candidate is not null)
                        {
                            turns = trimmedTurns;
                            redundantTrimmed = true;
                            activeTurnCount = turns.Count;
                        }
                    }
                }
            }
        }

        if (candidate is null)
        {
            // 无法降到预警线以下时，至少保证不超过可用预算（否则请求会超出模型上下文上限）。
            candidate = TryCompress(turns, summary, available, recentLimit, GetMinimumRecentKeep(turns, summary));
            if (candidate is null)
            {
                var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
                candidate = TryCompress(trimmedTurns, summary, available, recentLimit,
                    GetMinimumRecentKeep(trimmedTurns, summary));
                if (candidate is not null)
                {
                    turns = trimmedTurns;
                    redundantTrimmed = true;
                    activeTurnCount = turns.Count;
                }
            }
        }

        if (candidate is null)
        {
            // 摘要仍不可用时，允许保留全部原始轮次（只要不超可用预算），避免无谓丢弃历史。
            candidate = TryCompress(turns, summary, available, turns.Count, GetMinimumRecentKeep(turns, summary));
            if (candidate is null)
            {
                var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
                candidate = TryCompress(trimmedTurns, summary, available, trimmedTurns.Count,
                    GetMinimumRecentKeep(trimmedTurns, summary));
                if (candidate is not null)
                {
                    turns = trimmedTurns;
                    redundantTrimmed = true;
                    activeTurnCount = turns.Count;
                }
            }
        }

        if (candidate is null)
        {
            // 摘要不可用/放不下时，至少保留能放下的最近若干轮原文，而不是直接只剩当前轮。
            candidate = TryFitRecentWithoutSummary(turns, available, recentLimit);
            if (candidate is null)
            {
                var trimmedTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
                candidate = TryFitRecentWithoutSummary(trimmedTurns, available, recentLimit);
                if (candidate is not null)
                {
                    turns = trimmedTurns;
                    redundantTrimmed = true;
                    activeTurnCount = turns.Count;
                }
            }

            if (candidate is not null)
                fallbackWithoutSummary = true;
        }

        if (candidate is null)
        {
            // 最后兜底：只保留当前轮，并进一步压缩当前轮内容，避免直接触发模型上下文上限错误。
            var currentTurns = TrimRedundantMessages(turns, turns.Count - 1, trimCurrent: true);
            var currentMessages = currentTurns.Count > 0 ? currentTurns[^1].Messages : [];
            var fitted = FitCurrentTurn(currentMessages, available);
            candidate = new CompressedCandidate(fitted, SummaryBlock: null, RecentTurnCount: currentMessages.Count > 0 ? 1 : 0);
            redundantTrimmed = true;
            fallbackWithoutSummary = true;
        }

        if (summary is null && candidate.RecentTurnCount < turns.Count)
            fallbackWithoutSummary = true;

        var compressionUsage = CreateUsage(candidate.Messages, budget, systemTokens, toolTokens, runtimeReservedTokens,
            triggerLevel, activeTurnCount, candidate.RecentTurnCount,
            summaryInjected: candidate.SummaryBlock is not null, redundantTrimmed,
            fallbackWithoutSummary);

        LogUsage(compressionUsage, sessionId);
        return new ContextAssembly(candidate.Messages, systemPrompt, compressionUsage);
    }

    /// <summary>
    /// 压缩上下文时同步确保摘要；限制等待时间，超时或失败时返回 null，由调用方降级到原始历史。
    /// </summary>
    private async Task<SessionSummary?> EnsureSummaryAsync(string sessionId, int keepRecentTurns, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SummarySyncTimeout);

        try
        {
            return await _sessionSummaryService.EnsureCoveredAsync(sessionId, keepRecentTurns, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "等待会话摘要超过 {Seconds} 秒，本次压缩退回原始历史：Session={SessionId}",
                SummarySyncTimeout.TotalSeconds, sessionId);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "生成/更新会话摘要失败，将退回到裁剪原始历史：Session={SessionId}", sessionId);
            return null;
        }
    }

    // ===== 消息投影 =====

    private static List<ChatMessage> PrepareActiveMessages(IReadOnlyList<ChatMessage> history)
    {
        var result = new List<ChatMessage>(history.Count);
        foreach (var message in history)
        {
            if (!message.IsActive) continue;

            // 与 OpenAiService 保持一致：没有正文/推理/工具调用的 assistant 不参与上下文。
            if (message.Role == "assistant" &&
                string.IsNullOrEmpty(message.Content) &&
                string.IsNullOrEmpty(message.Reasoning) &&
                message.ToolCalls.Count == 0)
                continue;

            result.Add(message);
        }

        return result;
    }

    private static List<TurnGroup> GroupTurns(IReadOnlyList<ChatMessage> messages)
    {
        var turns = new List<TurnGroup>();
        var map = new Dictionary<string, TurnGroup>(StringComparer.Ordinal);
        var legacyIndex = 0;

        foreach (var message in messages)
        {
            var key = string.IsNullOrEmpty(message.TurnId)
                ? $"legacy:{++legacyIndex}"
                : message.TurnId;

            if (!map.TryGetValue(key, out var group))
            {
                group = new TurnGroup(key);
                map[key] = group;
                turns.Add(group);
            }

            group.Messages.Add(message);
        }

        return turns;
    }

    private static List<ChatMessage> Flatten(IEnumerable<TurnGroup> turns)
    {
        var result = new List<ChatMessage>();
        foreach (var turn in turns)
            result.AddRange(turn.Messages);
        return result;
    }

    /// <summary>
    /// 清理冗余内容：早期 reasoning、过长工具结果、重复/过长附件上下文。
    /// 默认保留当前轮不动，只在极端兜底时才清理当前轮。
    /// </summary>
    private static List<TurnGroup> TrimRedundantMessages(IReadOnlyList<TurnGroup> turns, int currentIndex,
        bool trimCurrent)
    {
        var result = new List<TurnGroup>(turns.Count);
        var seenOldAttachments = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < turns.Count; i++)
        {
            var isCurrent = i == currentIndex;
            var group = turns[i];
            var newGroup = new TurnGroup(group.TurnId);

            foreach (var message in group.Messages)
            {
                if (isCurrent && !trimCurrent)
                {
                    newGroup.Messages.Add(message);
                    continue;
                }

                if (message.Role == "assistant")
                {
                    if (!string.IsNullOrEmpty(message.Reasoning))
                        newGroup.Messages.Add(Clone(message, reasoning: string.Empty));
                    else
                        newGroup.Messages.Add(message);
                }
                else if (message.Role == "tool")
                {
                    var compressed = CompressToolResult(message.Content, OldToolResultChars);
                    newGroup.Messages.Add(compressed == message.Content
                        ? message
                        : Clone(message, content: compressed));
                }
                else if (message.Role == "system" &&
                         AttachmentContextFormatter.IsAttachmentContext(message.Content))
                {
                    var maxChars = isCurrent ? 1600 : OldAttachmentChars;
                    var content = AttachmentContextFormatter.TruncateForRequest(message.Content, maxChars);
                    if (!isCurrent && !seenOldAttachments.Add(content))
                        continue;

                    newGroup.Messages.Add(content == message.Content
                        ? message
                        : Clone(message, content: content));
                }
                else
                {
                    newGroup.Messages.Add(message);
                }
            }

            result.Add(newGroup);
        }

        return result;
    }

    /// <summary>
    /// 摘要覆盖到 CoveredToTurnId 为止；因此最后至少还要保留未覆盖的轮次，不能把它们直接丢掉。
    /// </summary>
    private static int GetMinimumRecentKeep(IReadOnlyList<TurnGroup> turns, SessionSummary? summary)
    {
        if (turns.Count == 0) return 0;
        if (summary is null || string.IsNullOrEmpty(summary.CoveredToTurnId))
            return turns.Count;

        var coveredIndex = -1;
        for (var i = 0; i < turns.Count; i++)
        {
            if (string.Equals(turns[i].TurnId, summary.CoveredToTurnId, StringComparison.Ordinal))
            {
                coveredIndex = i;
                break;
            }
        }

        if (coveredIndex < 0) return turns.Count;

        // 覆盖范围之后（含最后一轮）的轮次必须完整保留。
        return Math.Max(1, turns.Count - coveredIndex - 1);
    }

    private static CompressedCandidate? TryCompress(IReadOnlyList<TurnGroup> turns, SessionSummary? summary,
        int available, int maxRecentTurns, int minimumKeep)
    {
        if (turns.Count == 0)
            return new CompressedCandidate([], SummaryBlock: null, RecentTurnCount: 0);

        var maxKeep = Math.Min(Math.Max(1, maxRecentTurns), turns.Count);
        var minKeep = Math.Clamp(minimumKeep, 1, Math.Max(1, turns.Count));
        if (minKeep > maxKeep)
            return null;

        for (var keep = maxKeep; keep >= minKeep; keep--)
        {
            var selected = new List<ChatMessage>();
            for (var i = turns.Count - keep; i < turns.Count; i++)
                selected.AddRange(turns[i].Messages);

            var selectedTokens = EstimateHistoryTokens(selected);

            if (keep == turns.Count)
            {
                if (selectedTokens <= available)
                    return new CompressedCandidate(selected, SummaryBlock: null, RecentTurnCount: keep);
                continue;
            }

            // 没有可用的会话摘要时，不能丢弃被压缩掉的轮次。
            if (summary is null) continue;

            var remaining = available - selectedTokens;
            if (remaining <= 0) continue;

            var block = SessionSummaryFormatter.BuildContextBlock(summary, remaining);
            if (string.IsNullOrEmpty(block)) continue;

            var blockTokens = ContextTokenEstimator.EstimateText(block);
            if (selectedTokens + blockTokens > available) continue;

            var messages = new List<ChatMessage>(selected.Count + 1)
            {
                new()
                {
                    Role = "system",
                    Content = block,
                    TurnId = SummaryTurnId,
                    IsActive = true,
                },
            };
            messages.AddRange(selected);
            return new CompressedCandidate(messages, block, keep);
        }

        return null;
    }

    /// <summary>
    /// 摘要不可用时，尽量保留能放下的最近若干轮原文（丢弃更早轮次，由调用方标记降级）。
    /// </summary>
    private static CompressedCandidate? TryFitRecentWithoutSummary(IReadOnlyList<TurnGroup> turns,
        int available, int recentLimit)
    {
        if (turns.Count == 0)
            return new CompressedCandidate([], SummaryBlock: null, RecentTurnCount: 0);

        var maxKeep = Math.Min(Math.Max(1, recentLimit), turns.Count);
        for (var keep = maxKeep; keep >= 1; keep--)
        {
            var selected = new List<ChatMessage>();
            for (var i = turns.Count - keep; i < turns.Count; i++)
                selected.AddRange(turns[i].Messages);

            if (EstimateHistoryTokens(selected) <= available)
                return new CompressedCandidate(selected, SummaryBlock: null, RecentTurnCount: keep);
        }

        return null;
    }

    /// <summary>
    /// 当前轮被单独保留时仍超预算的兜底：清理推理、压缩工具结果、移除较早工具轮次，
    /// 最后才截断消息正文，保证请求不会超过模型硬上限。
    /// </summary>
    private static List<ChatMessage> FitCurrentTurn(IReadOnlyList<ChatMessage> messages, int available)
    {
        var current = messages.ToList();
        if (EstimateHistoryTokens(current) <= available)
            return current;

        current = current.Select(message =>
        {
            if (message.Role == "assistant" && !string.IsNullOrEmpty(message.Reasoning))
                return Clone(message, reasoning: string.Empty);

            if (message.Role == "tool")
            {
                var compressed = CompressToolResult(message.Content, 800);
                return compressed == message.Content ? message : Clone(message, content: compressed);
            }

            if (message.Role == "system" && AttachmentContextFormatter.IsAttachmentContext(message.Content))
            {
                var content = AttachmentContextFormatter.TruncateForRequest(message.Content, 1200);
                return content == message.Content ? message : Clone(message, content: content);
            }

            return message;
        }).ToList();

        if (EstimateHistoryTokens(current) <= available)
            return current;

        // 删除较早的完整工具轮次（assistant tool_calls + 紧随其后的 tool 结果），至少保留最后一组。
        var rounds = FindToolRounds(current);
        var removed = new HashSet<int>();
        for (var r = 0; r < rounds.Count - 1 && EstimateHistoryTokens(current
                 .Where((_, index) => !removed.Contains(index)).ToList()) > available; r++)
        {
            foreach (var index in rounds[r])
                removed.Add(index);
        }

        if (removed.Count > 0)
        {
            current = current.Where((_, index) => !removed.Contains(index)).ToList();
            if (EstimateHistoryTokens(current) <= available)
                return current;
        }

        // 已执行过的工具调用参数通常不再需要完整保留，折叠为合法的 JSON 预览。
        current = TrimToolCallArguments(current, available);
        if (EstimateHistoryTokens(current) <= available)
            return current;

        // 再逐个移除图片（从较早的消息开始），直到放得下。
        current = RemoveImagesUntilFits(current, available);
        if (EstimateHistoryTokens(current) <= available)
            return current;

        // 仍超限时截断非用户消息正文，最后才截断用户消息。
        var maxChars = 1000;
        while (maxChars >= 1 && EstimateHistoryTokens(current) > available)
        {
            var truncated = new List<ChatMessage>(current.Count);
            foreach (var message in current)
            {
                if (message.Role == "user")
                {
                    truncated.Add(message);
                    continue;
                }

                var content = message.Role == "tool" && maxChars >= 100
                    ? CompressToolResult(message.Content, maxChars)
                    : message.Content.Length <= maxChars
                        ? message.Content
                        : message.Content[..maxChars] + "…";

                if (content == message.Content)
                {
                    truncated.Add(message);
                    continue;
                }

                truncated.Add(Clone(message, content: content));
            }

            current = truncated;
            maxChars /= 2;
        }

        if (EstimateHistoryTokens(current) > available)
        {
            var nonUserTokens = EstimateHistoryTokens(current.Where(m => m.Role != "user").ToList());
            var userBudget = Math.Max(0, available - nonUserTokens);
            var userMessages = current.Where(m => m.Role == "user").ToList();
            if (userMessages.Count > 0)
            {
                // 不能为了“至少保留 64 个字符”而突破可用预算。
                var perUser = userBudget / userMessages.Count;
                current = current.Select(message =>
                {
                    if (message.Role != "user") return message;
                    if (perUser <= 0) return Clone(message, content: string.Empty);
                    if (message.Content.Length <= perUser) return message;

                    var content = perUser <= 1
                        ? "…"
                        : message.Content[..(perUser - 1)] + "…";
                    return Clone(message, content: content);
                }).ToList();
            }
        }

        return current;
    }

    /// <summary>
    /// 把工具调用参数折叠为短小的合法 JSON 预览；保留 tool_call id/name，
    /// 保证 assistant tool_calls 与后续 tool 结果的配对关系不被破坏。
    /// </summary>
    private static List<ChatMessage> TrimToolCallArguments(IReadOnlyList<ChatMessage> messages, int available)
    {
        var current = messages.ToList();
        for (var i = 0; i < current.Count && EstimateHistoryTokens(current) > available; i++)
        {
            var message = current[i];
            if (message.Role != "assistant" || message.ToolCalls.Count == 0)
                continue;

            if (!message.ToolCalls.Any(tc => tc.ArgumentsJson.Length > ToolArgumentPreviewChars))
                continue;

            var copy = Clone(message);
            foreach (var toolCall in copy.ToolCalls)
                toolCall.ArgumentsJson = TruncateToolArguments(toolCall.ArgumentsJson);
            current[i] = copy;
        }

        return current;
    }

    /// <summary>逐个移除图片直到放得下；只改本次发送副本，不改历史记录。</summary>
    private static List<ChatMessage> RemoveImagesUntilFits(IReadOnlyList<ChatMessage> messages, int available)
    {
        var current = messages.ToList();
        for (var i = 0; i < current.Count && EstimateHistoryTokens(current) > available; i++)
        {
            if (current[i].Images.Count == 0)
                continue;

            while (current[i].Images.Count > 0 && EstimateHistoryTokens(current) > available)
            {
                var remaining = current[i].Images.Count - 1;
                var copy = Clone(current[i]);
                copy.Images.Clear();
                for (var j = 0; j < remaining; j++)
                    copy.Images.Add(current[i].Images[j]);
                current[i] = copy;
            }
        }

        return current;
    }

    private static string TruncateToolArguments(string argumentsJson)
    {
        if (string.IsNullOrEmpty(argumentsJson) || argumentsJson.Length <= ToolArgumentPreviewChars)
            return argumentsJson;

        var preview = argumentsJson[..ToolArgumentPreviewChars];
        return JsonSerializer.Serialize(new
        {
            _truncated = true,
            preview,
        }, ToolArgumentPreviewJsonOptions);
    }

    private static List<List<int>> FindToolRounds(IReadOnlyList<ChatMessage> messages)
    {
        var rounds = new List<List<int>>();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role != "assistant" || messages[i].ToolCalls.Count == 0)
                continue;

            var group = new List<int> { i };
            var j = i + 1;
            while (j < messages.Count && messages[j].Role == "tool")
            {
                group.Add(j);
                j++;
            }

            rounds.Add(group);
            i = j - 1;
        }

        return rounds;
    }

    private static string CompressToolResult(string content, int maxChars)
    {
        if (string.IsNullOrEmpty(content) || content.Length <= maxChars)
            return content;

        var head = maxChars * 2 / 3;
        var tail = maxChars - head;
        var suffix = tail > 0 ? content[^tail..] : string.Empty;
        return content[..head] + "\n…[中间内容已省略]…\n" + suffix;
    }

    private static ChatMessage Clone(ChatMessage source, string? content = null, string? reasoning = null)
    {
        var copy = new ChatMessage
        {
            Role = source.Role,
            Content = content ?? source.Content,
            Reasoning = reasoning ?? source.Reasoning,
            ToolCallId = source.ToolCallId,
            IsActive = source.IsActive,
            VersionGroupId = source.VersionGroupId,
            VersionIndex = source.VersionIndex,
            TotalVersions = source.TotalVersions,
            TurnId = source.TurnId,
            DbId = source.DbId,
            ErrorMessage = source.ErrorMessage,
            AttachmentSummary = source.AttachmentSummary,
        };

        foreach (var image in source.Images)
            copy.Images.Add(image);

        foreach (var toolCall in source.ToolCalls)
        {
            copy.ToolCalls.Add(new ToolCallEntry
            {
                ToolCallId = toolCall.ToolCallId,
                ToolName = toolCall.ToolName,
                DisplayName = toolCall.DisplayName,
                ArgumentsJson = toolCall.ArgumentsJson,
                ResultJson = toolCall.ResultJson,
                Status = toolCall.Status,
            });
        }

        return copy;
    }

    // ===== Token 估算与统计 =====

    private static int EstimateHistoryTokens(IReadOnlyList<ChatMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
            total += EstimateMessageTokens(message);
        return total;
    }

    private static int EstimateMessageTokens(ChatMessage message)
    {
        if (message.Role == "system" && AttachmentContextFormatter.IsAttachmentContext(message.Content))
        {
            var content = AttachmentContextFormatter.TruncateForRequest(message.Content);
            return ContextTokenEstimator.EstimateMessage(message, content);
        }

        return ContextTokenEstimator.EstimateMessage(message);
    }

    /// <summary>
    /// OpenAiService 在当前请求末尾是工具消息且带截图路径时，会临时追加一条 user 图片消息。
    /// 这张图片不在历史消息里，但同样消耗上下文，需要提前预留空间。
    /// </summary>
    private static int EstimateRuntimeScreenshotReserveTokens(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0) return 0;

        var last = messages[^1];
        if (last.Role != "tool" || !ToolResult.TryExtractImagePath(last.Content, out _))
            return 0;

        var text = ToolLocalization.Text("Tool_ReadScreen_Msg_ImageInjected");
        return ContextTokenEstimator.PerMessageOverheadTokens + 3
             + ContextTokenEstimator.EstimateText(text)
             + ContextTokenEstimator.PerImageTokens;
    }

    private static ContextUsage CreateUsage(IReadOnlyList<ChatMessage> messages, ContextBudget budget,
        int systemTokens, int toolTokens, int runtimeReservedTokens, ContextPressureLevel triggerLevel,
        int activeTurnCount, int recentTurnCount, bool summaryInjected, bool redundantTrimmed,
        bool fallbackWithoutSummary)
    {
        var summaryTokens = 0;
        var historyTokens = 0;

        foreach (var message in messages)
        {
            if (message.Role == "system" && string.Equals(message.TurnId, SummaryTurnId, StringComparison.Ordinal))
                summaryTokens += ContextTokenEstimator.EstimateText(message.Content);
            else
                historyTokens += EstimateMessageTokens(message);
        }

        var totalTokens = systemTokens + toolTokens + summaryTokens + historyTokens + runtimeReservedTokens;

        return new ContextUsage(
            EstimatedTokens: totalTokens,
            SystemPromptTokens: systemTokens,
            ToolSchemaTokens: toolTokens,
            SummaryTokens: summaryTokens,
            HistoryTokens: historyTokens,
            RuntimeReservedTokens: runtimeReservedTokens,
            ContextWindowTokens: budget.ContextWindowTokens,
            OutputReserveTokens: budget.OutputReserveTokens,
            UsableBudgetTokens: budget.UsableTokens,
            WarningThresholdTokens: budget.WarningThresholdTokens,
            CompressionThresholdTokens: budget.CompressionThresholdTokens,
            TriggerLevel: triggerLevel,
            FinalLevel: budget.GetLevel(totalTokens),
            ActiveTurnCount: activeTurnCount,
            RecentTurnCount: recentTurnCount,
            SummaryInjected: summaryInjected,
            RedundantContentTrimmed: redundantTrimmed,
            FallbackWithoutSummary: fallbackWithoutSummary);
    }

    private void LogUsage(ContextUsage usage, string sessionId)
    {
        if (usage.TriggerLevel == ContextPressureLevel.Normal)
        {
            _logger.LogDebug(
                "上下文正常：Session={SessionId} {Usage} 预警={Warning} 压缩={Compression}",
                sessionId, usage.CompactText, usage.WarningThresholdTokens, usage.CompressionThresholdTokens);
            return;
        }

        _logger.LogInformation(
            "上下文{Trigger}→{Final}：Session={SessionId} {Usage} 摘要={Summary} 最近轮={Recent} 冗余清理={Trimmed} 降级={Fallback}",
            usage.TriggerLevel, usage.FinalLevel, sessionId, usage.CompactText,
            usage.SummaryInjected, usage.RecentTurnCount, usage.RedundantContentTrimmed,
            usage.FallbackWithoutSummary);
    }

    private sealed class TurnGroup(string turnId)
    {
        public string TurnId { get; } = turnId;
        public List<ChatMessage> Messages { get; } = new();
    }

    private sealed record CompressedCandidate(
        List<ChatMessage> Messages,
        string? SummaryBlock,
        int RecentTurnCount);
}
