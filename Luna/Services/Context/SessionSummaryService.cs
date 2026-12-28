using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Luna.Models;
using Microsoft.Extensions.Logging;

namespace Luna.Services;

/// <summary>
/// 会话级结构化摘要的生成与维护。
/// 默认覆盖近期窗口之外的较早轮次；压缩需要继续收缩时也可以按调用方要求覆盖更多轮次。
/// 摘要只作为模型上下文的背景资料；每一版都会持久化来源消息与覆盖轮次，历史消息本身永不删除。
/// </summary>
public sealed class SessionSummaryService
{
    private const int BackgroundBatchTurns = 3;
    private const int FullRebuildEveryVersions = 5;
    private const int SummaryMaxTokens = 2048;
    // 模型输出受 MaxTokens=2048 约束；这里留更宽裕的上限，避免存储阶段过早丢弃信息。
    // 注入上下文时仍会按本次可用预算再次裁剪。
    private const int MaxStoredSummaryTokens = 4000;
    private const int SummaryInputSafetyTokens = 256;

    private const int MaxUserChars = 8000;
    private const int MaxAssistantChars = 6000;
    private const int MaxToolResultChars = 600;
    private const int MaxAttachmentChars = 1200;
    private const int MaxSystemChars = 800;

    private readonly MessageRepository _messageRepo;
    private readonly SessionSummaryRepository _summaryRepo;
    private readonly IAiService _aiService;
    private readonly AiSettings _settings;
    private readonly ILogger<SessionSummaryService> _logger;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SessionSummaryService(MessageRepository messageRepo, SessionSummaryRepository summaryRepo,
        IAiService aiService, AiSettings settings, ILogger<SessionSummaryService> logger)
    {
        _messageRepo = messageRepo;
        _summaryRepo = summaryRepo;
        _aiService = aiService;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>在后台检查并更新摘要；异常只记录日志。</summary>
    public void TriggerIfNeeded(string sessionId, bool force = false)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await UpdateCoreAsync(sessionId, force, GetDefaultKeepRecentTurns(), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "会话摘要后台更新失败：Session={SessionId}", sessionId);
            }
        });
    }

    /// <summary>
    /// 确保摘要覆盖除最近 <paramref name="keepRecentTurns"/> 轮外的全部活动轮次。
    /// 默认保留设置中的近期轮数；压缩时若需继续丢弃近期轮次，可传更小的值。
    /// </summary>
    public async Task<SessionSummary?> EnsureCoveredAsync(string sessionId, int keepRecentTurns, CancellationToken ct)
    {
        var keep = Math.Clamp(keepRecentTurns, 1, 32);
        await UpdateCoreAsync(sessionId, force: true, keep, ct);

        var summary = await _summaryRepo.GetLatestValidAsync(sessionId);
        if (summary is null) return null;

        var turns = await LoadTurnsAsync(sessionId);
        if (turns.Count <= 1) return summary;

        var required = Math.Max(0, turns.Count - keep);
        // 只有确实覆盖所需轮次的摘要才能用于压缩，避免丢弃未被摘要覆盖的轮次。
        var covered = GetCoveredTurnCount(summary, turns);
        if (!IsCoverageValid(summary, turns) || covered < required)
        {
            _logger.LogWarning(
                "会话摘要尚未覆盖所需轮次，本次不使用摘要：Session={SessionId} Version={Version} Required={Required} Covered={Covered}",
                sessionId, summary.Version, required, covered);
            return null;
        }

        return summary;
    }

    /// <summary>使用设置中的近期轮数确保摘要覆盖。</summary>
    public Task<SessionSummary?> EnsureCoveredAsync(string sessionId, CancellationToken ct)
        => EnsureCoveredAsync(sessionId, GetDefaultKeepRecentTurns(), ct);

    private int GetDefaultKeepRecentTurns() => Math.Clamp(_settings.ContextRecentTurns, 1, 32);

    /// <summary>检查当前摘要是否仍与活动历史一致；分支/版本变更导致不一致时标记失效。</summary>
    public async Task InvalidateIfStaleAsync(string sessionId)
    {
        // 快速路径：摘要仍有效时不等待正在进行的后台摘要任务。
        var latest = await _summaryRepo.GetLatestAsync(sessionId);
        if (latest is null || latest.IsInvalidated) return;

        var turns = await LoadTurnsAsync(sessionId);
        if (IsCoverageValid(latest, turns)) return;

        var gate = _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            latest = await _summaryRepo.GetLatestAsync(sessionId);
            if (latest is null || latest.IsInvalidated) return;

            turns = await LoadTurnsAsync(sessionId);
            if (!IsCoverageValid(latest, turns))
            {
                await _summaryRepo.InvalidateAsync(sessionId, "active history changed");
                _logger.LogInformation("会话摘要因历史分支变化已失效：Session={SessionId} Version={Version}",
                    sessionId, latest.Version);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task UpdateCoreAsync(string sessionId, bool force, int keepRecentTurns, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var turns = await LoadTurnsAsync(sessionId);
            if (turns.Count <= 1) return;

            // 最近 keepRecentTurns 轮（含最后一轮）保留为原始对话，其余轮次进入摘要。
            var targetCount = Math.Max(0, turns.Count - Math.Clamp(keepRecentTurns, 1, 32));
            if (targetCount <= 0) return;

            var latest = await _summaryRepo.GetLatestAsync(sessionId);
            SessionSummary? valid = null;
            if (latest is not null && !latest.IsInvalidated)
            {
                if (IsCoverageValid(latest, turns))
                {
                    valid = latest;
                }
                else
                {
                    await _summaryRepo.InvalidateAsync(sessionId, "active history changed");
                    _logger.LogInformation("会话摘要覆盖范围已变化，重建：Session={SessionId} Version={Version}",
                        sessionId, latest.Version);
                }
            }

            var covered = valid is null ? 0 : GetCoveredTurnCount(valid, turns);
            if (covered >= targetCount) return;

            if (!force && targetCount - covered < BackgroundBatchTurns)
                return;

            await BuildAsync(sessionId, turns, targetCount, valid, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task BuildAsync(string sessionId, List<Turn> turns, int targetCount,
        SessionSummary? valid, CancellationToken ct)
    {
        var budget = ContextBudgets.Create(_settings, _settings.EffectiveBackgroundModel, SummaryMaxTokens);
        var inputBudget = Math.Max(1024, (int)(budget.UsableTokens * 0.90));

        var lastFullVersion = await _summaryRepo.GetLastFullRebuildVersionAsync(sessionId);
        var shouldAttemptFull = valid is null || valid.Version - lastFullVersion >= FullRebuildEveryVersions;

        // 优先根据原始消息完整重建，避免在旧摘要上无限递归压缩造成细节持续丢失。
        if (shouldAttemptFull)
        {
            var fullBudget = GetSourceBudget(inputBudget, existingJson: null, mode: "full");
            if (TryBuildSourceText(turns, 0, targetCount, fullBudget, out var fullSource))
            {
                var summaryJson = await CallModelAsync(fullSource, existingJson: null, mode: "full", ct);
                if (summaryJson is not null)
                {
                    await SaveAsync(sessionId, turns, targetCount, summaryJson, "full");
                    return;
                }
            }
            else
            {
                _logger.LogDebug(
                    "待压缩原始消息超过摘要模型输入预算，改用增量合并：Session={SessionId} Turns={Turns}",
                    sessionId, targetCount);
            }
        }

        // 原始消息超过摘要模型输入预算时，退化为增量合并（无旧摘要时分段首次构建）。
        var existingJson = valid?.SummaryJson;
        var start = valid is null ? 0 : GetCoveredTurnCount(valid, turns);
        var index = start;

        while (index < targetCount)
        {
            var sourceBudget = GetSourceBudget(inputBudget, existingJson, mode: "incremental");
            var (end, source) = TakeTurnsWithinBudget(turns, index, targetCount, sourceBudget);
            if (end <= index)
            {
                _logger.LogWarning("会话摘要分段构建未能前进：Session={SessionId} Index={Index}", sessionId, index);
                return;
            }

            var mode = existingJson is null ? "chunk" : "incremental";
            var summaryJson = await CallModelAsync(source, existingJson, mode, ct);
            if (summaryJson is null) return;

            if (!await SaveAsync(sessionId, turns, end, summaryJson, mode))
                return;

            existingJson = summaryJson;
            index = end;
        }
    }

    private async Task<string?> CallModelAsync(string conversation, string? existingJson,
        string mode, CancellationToken ct)
    {
        var prompt = BuildPrompt(mode, existingJson, conversation);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var raw = await _aiService.ChatAsync(
                    [new ChatMessage { Role = "user", Content = prompt }],
                    new AiRequestOptions
                    {
                        Temperature = 0,
                        MaxTokens = SummaryMaxTokens,
                        IncludeTools = false,
                        IncludeSystemPrompt = false,
                        DeepThinking = false,
                        IsBackgroundTask = true,
                        ResponseFormat = "json_object",
                    },
                    ct);

                var normalized = SessionSummaryFormatter.Normalize(raw);
                var trimmed = SessionSummaryFormatter.TrimToTokenBudget(normalized, MaxStoredSummaryTokens);
                if (!string.IsNullOrWhiteSpace(trimmed) && trimmed != "{}")
                    return trimmed;

                _logger.LogWarning("会话摘要解析结果为空或超限：Attempt={Attempt}", attempt);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "会话摘要生成失败：Attempt={Attempt}", attempt);
            }
        }

        return null;
    }

    private async Task<bool> SaveAsync(string sessionId, List<Turn> turns, int coveredCount,
        string summaryJson, string buildMode)
    {
        if (coveredCount <= 0 || coveredCount > turns.Count)
            return false;

        // 生成期间历史可能被编辑/切换分支：保存前核对覆盖范围内的活动消息没有变化。
        var currentTurns = await LoadTurnsAsync(sessionId);
        if (!TurnsUnchanged(currentTurns, turns, coveredCount))
        {
            _logger.LogWarning("会话摘要在生成期间历史发生变化，丢弃本次结果：Session={SessionId}", sessionId);
            return false;
        }

        var sourceIds = new List<long>();
        var firstTurn = currentTurns[0];
        var lastTurn = currentTurns[coveredCount - 1];

        for (var i = 0; i < coveredCount; i++)
        {
            foreach (var message in currentTurns[i].Messages)
            {
                if (message.Id > 0)
                    sourceIds.Add(message.Id);
            }
        }

        var record = new SessionSummary
        {
            SessionId = sessionId,
            Version = await _summaryRepo.GetNextVersionAsync(sessionId),
            SummaryJson = summaryJson,
            CoveredFromTurnId = firstTurn.TurnId,
            CoveredToTurnId = lastTurn.TurnId,
            CoveredFromMessageId = firstTurn.Messages.FirstOrDefault(m => m.Id > 0)?.Id,
            CoveredToMessageId = lastTurn.Messages.LastOrDefault(m => m.Id > 0)?.Id,
            SourceMessageIds = JsonSerializer.Serialize(sourceIds),
            CoveredTurnCount = coveredCount,
            TokenCount = ContextTokenEstimator.EstimateText(summaryJson),
            Model = _settings.EffectiveBackgroundModel,
            BuildMode = buildMode,
            IsInvalidated = false,
            CreatedAtUtc = DateTime.UtcNow.ToString("O"),
        };

        await _summaryRepo.InsertAsync(record);
        _logger.LogInformation(
            "会话摘要已保存：Session={SessionId} Version={Version} Mode={Mode} Turns={Turns} Tokens={Tokens}",
            sessionId, record.Version, buildMode, coveredCount, record.TokenCount);
        return true;
    }

    // ===== 摘要输入构造 =====

    private int GetSourceBudget(int inputBudget, string? existingJson, string mode)
    {
        var template = BuildPrompt(mode, existingJson, string.Empty);
        var overhead = ContextTokenEstimator.EstimateText(template);
        return Math.Max(0, inputBudget - overhead - SummaryInputSafetyTokens);
    }

    private static string BuildPrompt(string mode, string? existingJson, string conversation)
    {
        var modeText = mode switch
        {
            "full" => "完整重建：只依据本次提供的原始对话重新提取摘要，不参考任何旧摘要。",
            "chunk" => "分段构建：本次只依据“待总结对话”生成第一版摘要。",
            _ => "增量更新：把“已有摘要”和本次“待总结对话”合并为新摘要；新信息与旧摘要冲突时，以本次对话为准。",
        };

        return PromptTemplate.Format(DefaultPrompts.SessionSummaryPrompt, new Dictionary<string, string>
        {
            ["{mode}"] = modeText,
            ["{existing_summary}"] = string.IsNullOrWhiteSpace(existingJson) ? "（无）" : existingJson,
            ["{conversation}"] = conversation,
        });
    }

    private static bool TryBuildSourceText(List<Turn> turns, int start, int end, int budget, out string source)
    {
        var sb = new StringBuilder();
        var tokens = 0;

        for (var i = start; i < end; i++)
        {
            var turnText = BuildTurnText(turns[i]);
            var turnTokens = ContextTokenEstimator.EstimateText(turnText);
            if (tokens + turnTokens > budget)
            {
                source = string.Empty;
                return false;
            }

            sb.Append(turnText);
            tokens += turnTokens;
        }

        source = sb.ToString();
        return true;
    }

    private static (int End, string Source) TakeTurnsWithinBudget(List<Turn> turns, int start, int end, int budget)
    {
        if (budget <= 0)
            return (start, string.Empty);

        var sb = new StringBuilder();
        var tokens = 0;
        var index = start;

        for (; index < end; index++)
        {
            var turnText = BuildTurnText(turns[index]);
            var turnTokens = ContextTokenEstimator.EstimateText(turnText);

            if (index == start && turnTokens > budget)
            {
                // 单轮对话本身就超过摘要模型输入预算时，只保留能容纳的部分；
                // 预算过小到连一个字都放不下时直接放弃，不能强行超出预算。
                var truncated = TruncateToTokens(turnText, budget);
                if (string.IsNullOrEmpty(truncated))
                    return (start, string.Empty);

                sb.Append(truncated);
                index++;
                break;
            }

            if (tokens + turnTokens > budget)
                break;

            sb.Append(turnText);
            tokens += turnTokens;
        }

        return (index, sb.ToString());
    }

    private static string BuildTurnText(Turn turn)
    {
        var sb = new StringBuilder();
        foreach (var message in turn.Messages)
        {
            switch (message.Role)
            {
                case "user":
                {
                    if (!string.IsNullOrWhiteSpace(message.Content))
                        AppendSection(sb, "[用户] ", Truncate(message.Content, MaxUserChars));
                    break;
                }
                case "assistant":
                {
                    if (!string.IsNullOrWhiteSpace(message.Content))
                        AppendSection(sb, "[助手] ", Truncate(message.Content, MaxAssistantChars));

                    AppendToolCalls(sb, message.ToolCallsJson);
                    break;
                }
                case "tool":
                {
                    var text = message.Content.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                    if (text.Length > 0)
                        AppendSection(sb, "[工具结果] ", TruncateMiddle(text, MaxToolResultChars));
                    break;
                }
                case "system":
                {
                    if (AttachmentContextFormatter.IsAttachmentContext(message.Content))
                    {
                        var text = AttachmentContextFormatter.TruncateForRequest(message.Content, MaxAttachmentChars);
                        AppendSection(sb, "[附件上下文] ", text);
                    }
                    else if (!string.IsNullOrWhiteSpace(message.Content))
                    {
                        AppendSection(sb, "[系统] ", Truncate(message.Content, MaxSystemChars));
                    }
                    break;
                }
            }
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private static void AppendSection(StringBuilder sb, string prefix, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.Append(prefix).AppendLine(text.Trim());
    }

    private static void AppendToolCalls(StringBuilder sb, string toolCallsJson)
    {
        if (string.IsNullOrWhiteSpace(toolCallsJson)) return;

        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            foreach (var call in doc.RootElement.EnumerateArray())
            {
                var name = GetJsonProperty(call, "ToolName");
                if (string.IsNullOrEmpty(name)) name = "工具";
                var args = GetJsonProperty(call, "ArgumentsJson");
                args = Truncate(args, 400);

                sb.Append("[调用工具] ").Append(name);
                if (!string.IsNullOrWhiteSpace(args))
                    sb.Append('(').Append(args).Append(')');
                sb.AppendLine();
            }
        }
        catch (JsonException)
        {
            // 忽略无法解析的工具调用记录
        }
    }

    private static string GetJsonProperty(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();
        }

        return string.Empty;
    }

    private static string TruncateToTokens(string text, int maxTokens)
    {
        if (ContextTokenEstimator.EstimateText(text) <= maxTokens) return text;

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (ContextTokenEstimator.EstimateText(text[..mid]) <= maxTokens)
                low = mid;
            else
                high = mid - 1;
        }

        return low <= 0 ? string.Empty : text[..low] + "…";
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= max ? value : value[..max] + "…";
    }

    /// <summary>保留开头和结尾，避免把工具输出末尾的错误信息截掉。</summary>
    private static string TruncateMiddle(string text, int max)
    {
        if (text.Length <= max) return text;
        var head = max * 2 / 3;
        var tail = max - head;
        return text[..head] + "\n…\n" + (tail > 0 ? text[^tail..] : string.Empty);
    }

    // ===== 轮次分组与覆盖校验 =====

    private async Task<List<Turn>> LoadTurnsAsync(string sessionId)
    {
        var messages = await _messageRepo.GetBySessionAsync(sessionId);
        var turns = new List<Turn>();
        var map = new Dictionary<string, Turn>(StringComparer.Ordinal);

        foreach (var message in messages)
        {
            if (!message.IsActive) continue;

            // 空 assistant 是运行期占位/错误提示，不参与上下文和摘要。
            if (message.Role == "assistant" &&
                string.IsNullOrWhiteSpace(message.Content) &&
                string.IsNullOrWhiteSpace(message.ReasoningContent) &&
                string.IsNullOrWhiteSpace(message.ToolCallsJson))
                continue;

            var key = string.IsNullOrEmpty(message.TurnId) ? $"legacy:{message.Id}" : message.TurnId;
            if (!map.TryGetValue(key, out var turn))
            {
                turn = new Turn(key);
                map[key] = turn;
                turns.Add(turn);
            }

            turn.Messages.Add(message);
        }

        return turns;
    }

    private static bool IsCoverageValid(SessionSummary summary, IReadOnlyList<Turn> turns)
    {
        if (turns.Count == 0) return false;

        var fromIndex = FindTurnIndex(turns, summary.CoveredFromTurnId);
        var toIndex = FindTurnIndex(turns, summary.CoveredToTurnId);
        if (fromIndex != 0 || toIndex < 0) return false;
        if (summary.CoveredTurnCount <= 0 || summary.CoveredTurnCount != toIndex + 1) return false;

        HashSet<long> sourceIds;
        try
        {
            sourceIds = JsonSerializer.Deserialize<List<long>>(summary.SourceMessageIds)?.ToHashSet() ?? [];
        }
        catch (JsonException)
        {
            return false;
        }

        if (sourceIds.Count == 0) return false;

        for (var i = 0; i <= toIndex; i++)
        {
            foreach (var message in turns[i].Messages)
            {
                if (message.Id > 0 && !sourceIds.Contains(message.Id))
                    return false;
            }
        }

        return true;
    }

    private static int GetCoveredTurnCount(SessionSummary summary, IReadOnlyList<Turn> turns)
    {
        var index = FindTurnIndex(turns, summary.CoveredToTurnId);
        return index < 0 ? 0 : index + 1;
    }

    private static int FindTurnIndex(IReadOnlyList<Turn> turns, string? turnId)
    {
        if (string.IsNullOrEmpty(turnId)) return -1;
        for (var i = 0; i < turns.Count; i++)
        {
            if (string.Equals(turns[i].TurnId, turnId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool TurnsUnchanged(IReadOnlyList<Turn> current, IReadOnlyList<Turn> snapshot, int count)
    {
        if (current.Count < count) return false;

        for (var i = 0; i < count; i++)
        {
            var a = current[i];
            var b = snapshot[i];
            if (!string.Equals(a.TurnId, b.TurnId, StringComparison.Ordinal)) return false;
            if (a.Messages.Count != b.Messages.Count) return false;

            for (var j = 0; j < a.Messages.Count; j++)
            {
                if (a.Messages[j].Id != b.Messages[j].Id)
                    return false;
            }
        }

        return true;
    }

    private sealed class Turn(string turnId)
    {
        public string TurnId { get; } = turnId;
        public List<Message> Messages { get; } = new();
    }
}
