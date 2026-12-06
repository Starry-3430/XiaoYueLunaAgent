using Dapper;
using Luna.Models;
using Microsoft.Data.Sqlite;

namespace Luna.Services.Data;

/// <summary>附件的数据库访问（Attachments 表）。</summary>
public class AttachmentRepository
{
    private readonly DatabaseInitializer _db;
    public AttachmentRepository(DatabaseInitializer db) => _db = db;

    /// <summary>插入一条附件记录。转换结果在落库前收缩，避免大文件把数据库撑大。</summary>
    public async Task AddAsync(Attachment a)
    {
        a.ConvertedMarkdown = AttachmentContentProcessor.ClampForStorage(a.ConvertedMarkdown);

        using var conn = new SqliteConnection(_db.ConnectionString);
        await conn.ExecuteAsync(
            @"INSERT INTO Attachments
              (Id, SessionId, TurnId, FileName, FileExtension, FileSize, Sha256, StoredPath, ConvertedMarkdown, CreatedAtUtc)
              VALUES
              (@Id, @SessionId, @TurnId, @FileName, @FileExtension, @FileSize, @Sha256, @StoredPath, @ConvertedMarkdown, @CreatedAtUtc)", a);
    }

    /// <summary>按主键查询。</summary>
    public async Task<Attachment?> GetAsync(string id)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.QueryFirstOrDefaultAsync<Attachment>(
            "SELECT * FROM Attachments WHERE Id = @Id", new { Id = id });
    }

    /// <summary>按内容哈希查询（内容寻址去重用）。</summary>
    public async Task<Attachment?> GetBySha256Async(string sha256)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.QueryFirstOrDefaultAsync<Attachment>(
            "SELECT * FROM Attachments WHERE Sha256 = @Sha256 ORDER BY CreatedAtUtc LIMIT 1",
            new { Sha256 = sha256 });
    }

    /// <summary>查询全部附件（按创建时间倒序），用于附件管理界面。</summary>
    public async Task<List<Attachment>> GetAllAsync()
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        var rows = await conn.QueryAsync<Attachment>(
            "SELECT * FROM Attachments ORDER BY CreatedAtUtc DESC");
        return rows.ToList();
    }

    /// <summary>查询某个会话下的全部附件。</summary>
    public async Task<List<Attachment>> GetBySessionAsync(string sessionId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        var rows = await conn.QueryAsync<Attachment>(
            "SELECT * FROM Attachments WHERE SessionId = @SessionId ORDER BY CreatedAtUtc",
            new { SessionId = sessionId });
        return rows.ToList();
    }

    /// <summary>查询某个轮次下的全部附件。</summary>
    public async Task<List<Attachment>> GetByTurnAsync(string turnId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        var rows = await conn.QueryAsync<Attachment>(
            "SELECT * FROM Attachments WHERE TurnId = @TurnId ORDER BY CreatedAtUtc",
            new { TurnId = turnId });
        return rows.ToList();
    }

    /// <summary>更新附件转换后的 Markdown 内容（同样按存储上限收缩）。</summary>
    public async Task<int> UpdateConvertedMarkdownAsync(string id, string? markdown)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.ExecuteAsync(
            "UPDATE Attachments SET ConvertedMarkdown = @Markdown WHERE Id = @Id",
            new { Id = id, Markdown = AttachmentContentProcessor.ClampForStorage(markdown) });
    }

    /// <summary>删除一条附件记录。</summary>
    public async Task<int> DeleteAsync(string id)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.ExecuteAsync("DELETE FROM Attachments WHERE Id = @Id", new { Id = id });
    }

    /// <summary>删除某个轮次下的全部附件记录（用于清理失败的重写分支）。</summary>
    public async Task<int> DeleteByTurnAsync(string turnId)
    {
        using var conn = new SqliteConnection(_db.ConnectionString);
        return await conn.ExecuteAsync("DELETE FROM Attachments WHERE TurnId = @TurnId", new { TurnId = turnId });
    }

    /// <summary>仅保留最新的 <paramref name="maxCount"/> 条附件记录，返回被删除的最旧记录。</summary>
    public async Task<List<Attachment>> TrimToLimitAsync(int maxCount)
    {
        if (maxCount < 0) maxCount = 0;

        using var conn = new SqliteConnection(_db.ConnectionString);
        await conn.OpenAsync();
        using var tx = conn.BeginTransaction();

        var removed = (await conn.QueryAsync<Attachment>(
            @"SELECT * FROM Attachments
              WHERE Id NOT IN (
                  SELECT Id FROM Attachments
                  ORDER BY CreatedAtUtc DESC, rowid DESC
                  LIMIT @MaxCount
              )",
            new { MaxCount = maxCount }, tx)).ToList();

        if (removed.Count > 0)
        {
            await conn.ExecuteAsync(
                "DELETE FROM Attachments WHERE Id IN @Ids",
                new { Ids = removed.Select(a => a.Id).ToList() }, tx);
        }

        tx.Commit();
        return removed;
    }
}
