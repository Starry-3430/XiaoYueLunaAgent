// 会话级结构化摘要数据访问（版本、覆盖范围、来源消息、失效标记）

using Dapper;
using Luna.Models;
using Microsoft.Data.Sqlite;

namespace Luna.Services;

public class SessionSummaryRepository
{
    private readonly DatabaseInitializer _db;
    public SessionSummaryRepository(DatabaseInitializer db) => _db = db;

    /// <summary>获取当前有效的摘要版本（版本号最高且未失效）。</summary>
    public async Task<SessionSummary?> GetLatestValidAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.QueryFirstOrDefaultAsync<SessionSummary>(
            @"SELECT * FROM SessionSummaries
              WHERE SessionId = @SessionId AND IsInvalidated = 0
              ORDER BY Version DESC LIMIT 1",
            new { SessionId = sessionId });
    }

    /// <summary>获取任意最新版本（包含已失效版本），用于判断下一个版本号与审计。</summary>
    public async Task<SessionSummary?> GetLatestAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.QueryFirstOrDefaultAsync<SessionSummary>(
            @"SELECT * FROM SessionSummaries
              WHERE SessionId = @SessionId
              ORDER BY Version DESC LIMIT 1",
            new { SessionId = sessionId });
    }

    public async Task<int> GetNextVersionAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        var max = await conn.ExecuteScalarAsync<int>(
            "SELECT COALESCE(MAX(Version), 0) FROM SessionSummaries WHERE SessionId = @SessionId",
            new { SessionId = sessionId });
        return max + 1;
    }

    /// <summary>最近一次完整重建（BuildMode = full）的版本号；没有时返回 0。</summary>
    public async Task<int> GetLastFullRebuildVersionAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.ExecuteScalarAsync<int>(
            @"SELECT COALESCE(MAX(Version), 0) FROM SessionSummaries
              WHERE SessionId = @SessionId AND BuildMode = 'full' AND IsInvalidated = 0",
            new { SessionId = sessionId });
    }

    public async Task InsertAsync(SessionSummary summary)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        summary.Id = await conn.ExecuteScalarAsync<long>(
            @"INSERT INTO SessionSummaries
                  (SessionId, Version, SummaryJson, CoveredFromTurnId, CoveredToTurnId,
                   CoveredFromMessageId, CoveredToMessageId, SourceMessageIds, CoveredTurnCount,
                   TokenCount, Model, BuildMode, IsInvalidated, InvalidatedAtUtc, CreatedAtUtc)
              VALUES
                  (@SessionId, @Version, @SummaryJson, @CoveredFromTurnId, @CoveredToTurnId,
                   @CoveredFromMessageId, @CoveredToMessageId, @SourceMessageIds, @CoveredTurnCount,
                   @TokenCount, @Model, @BuildMode, @IsInvalidated, @InvalidatedAtUtc, @CreatedAtUtc);
              SELECT last_insert_rowid();", summary);
    }

    /// <summary>把当前有效摘要全部标记为失效（历史记录保留用于审计）。</summary>
    public async Task InvalidateAsync(string sessionId, string reason)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        await conn.ExecuteAsync(
            @"UPDATE SessionSummaries
              SET IsInvalidated = 1, InvalidatedAtUtc = @Now
              WHERE SessionId = @SessionId AND IsInvalidated = 0",
            new { SessionId = sessionId, Now = DateTime.UtcNow.ToString("O") });
    }

    public async Task DeleteBySessionAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        await conn.ExecuteAsync(
            "DELETE FROM SessionSummaries WHERE SessionId = @SessionId",
            new { SessionId = sessionId });
    }
}
