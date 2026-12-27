using System.Globalization;
using System.IO;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Luna.Services;

/// <summary>
/// SQLite 初始化：建表、索引、列迁移、逻辑日期迁移、WAL 设置
/// </summary>
public class DatabaseInitializer
{
    /// <summary>当前架构版本，用于执行一次性数据迁移。</summary>
    private const long CurrentSchemaVersion = 2;

    /// <summary>逻辑日期迁移的版本号；后续新增迁移时不要改动它。</summary>
    private const long LogicalDateSchemaVersion = 1;

    /// <summary>超长附件正文迁移的版本号。</summary>
    private const long AttachmentPayloadSchemaVersion = CurrentSchemaVersion;

    private readonly string _dbPath;
    private readonly ILogger<DatabaseInitializer> _logger;

    // 命令级兜底超时：避免迁移/VACUUM 在异常文件锁下无限等待，导致启动一直无窗口。
    public string ConnectionString => $"Data Source={_dbPath};Default Timeout=60";

    public DatabaseInitializer(ILogger<DatabaseInitializer> logger)
        : this(logger, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Luna", "database", "LunaData.db"))
    {
    }

    /// <summary>指定数据库路径（测试/诊断用，避免触碰用户真实数据）。</summary>
    internal DatabaseInitializer(ILogger<DatabaseInitializer> logger, string dbPath)
    {
        _logger = logger;
        var directory = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        _dbPath = dbPath;
    }

    public void Initialize()
    {
        using var conn = new SqliteConnection(ConnectionString);
        conn.Open();

        // 迁移/收缩期间可能遇到其它连接的读事务，给 SQLite 一点等待时间，避免直接失败。
        conn.Execute("PRAGMA busy_timeout = 15000;");
        conn.Execute("PRAGMA journal_mode = WAL;");
        conn.Execute("PRAGMA synchronous = NORMAL;");
        conn.Execute("PRAGMA foreign_keys = ON;");

        var check = conn.ExecuteScalar<string>("PRAGMA quick_check;");
        if (check != "ok")
        {
            _logger.LogError("数据库损坏：{Result}", check);
            throw new InvalidOperationException("数据库损坏");
        }

        MigrateAttachmentsTable(conn);   // 必须在 CreateTablesSql 建索引前重建旧结构
        conn.Execute(CreateTablesSql);  // 全部 IF NOT EXISTS
        AddReasoningContentColumn(conn);
        AddToolCallsJsonColumn(conn);
        AddToolCallIdColumn(conn);
        AddErrorMessageColumn(conn);
        AddMessageVersionColumns(conn);
        AddLastFollowUpColumn(conn);
        MigrateLogicalDates(conn);
        MigrateOversizedAttachmentPayloads(conn);

        // 会话加载/删除按 SessionId 过滤；之前只有 (TurnId, SessionId, LogicalDate) 复合索引，
        // 打开会话会退化成全表扫描。放在收缩之后再建，避免迁移期间重复重建大索引。
        conn.Execute("CREATE INDEX IF NOT EXISTS IX_Messages_SessionId ON Messages(SessionId, Id);");

        _logger.LogInformation("数据库初始化完成：{Path}", _dbPath);
    }

    /// <summary>
    /// 一次性迁移：早期版本用 UTC 日期写入 LogicalDate，现统一改为
    /// <see cref="LogicalDate"/>（本地时间 -4 小时）。迁移依据 CreatedAtUtc 重算，天然幂等，
    /// 由 PRAGMA user_version 控制只执行一次。
    /// </summary>
    private void MigrateLogicalDates(SqliteConnection conn)
    {
        var version = conn.ExecuteScalar<long>("PRAGMA user_version;");
        if (version >= LogicalDateSchemaVersion) return;

        var messages = RecomputeMessageLogicalDates(conn);
        var summaries = RecomputeTurnSummaryLogicalDates(conn);

        conn.Execute($"PRAGMA user_version = {LogicalDateSchemaVersion};");

        if (messages > 0 || summaries > 0)
            _logger.LogInformation("逻辑日期迁移完成：Messages {Messages} 行，TurnSummaries {Summaries} 行",
                messages, summaries);
    }

    /// <summary>
    /// 一次性迁移：早期版本会把附件转换后的完整 Markdown 原样写进会话（system 消息）
    /// 和 Attachments 表。一份 30 MB 的 CSV 会产生近 40 MB 文本，并且被存两份，
    /// 使数据库膨胀到近百 MB，拖慢启动校验、会话加载与每日备份。
    ///
    /// 发送给模型时本来就会把附件正文截到 3000 字符（见 OpenAiService.TruncateAttachmentContext），
    /// 完整文件也始终保存在 blob 与原始路径中，因此这里把历史数据收缩到
    /// <see cref="AttachmentContentProcessor.MaxStoredChars"/>，再用 VACUUM 归还磁盘空间。
    /// 由 PRAGMA user_version 控制只执行一次；VACUUM 失败则不写版本号，下次启动重试。
    /// </summary>
    private void MigrateOversizedAttachmentPayloads(SqliteConnection conn)
    {
        var version = conn.ExecuteScalar<long>("PRAGMA user_version;");
        if (version >= AttachmentPayloadSchemaVersion) return;

        var maxChars = AttachmentContentProcessor.MaxStoredChars;
        var oldBytes = GetDatabaseSizeBytes(conn);
        int messageCount;
        int attachmentCount;

        try
        {
            messageCount = ShrinkOversizedMessages(conn, maxChars);
            attachmentCount = ShrinkOversizedAttachments(conn, maxChars);
        }
        catch (Exception ex)
        {
            // 数据收缩失败不应阻止应用启动；下次启动会重试。
            _logger.LogError(ex, "收缩超长附件正文失败，将在下次启动重试");
            return;
        }

        // 删除/收缩后数据页进入 freelist；VACUUM 才能真正缩小文件，避免每次启动继续扫描空闲页。
        try
        {
            conn.Execute("VACUUM;");
            conn.Execute("PRAGMA wal_checkpoint(TRUNCATE);");
            conn.Execute($"PRAGMA user_version = {AttachmentPayloadSchemaVersion};");
        }
        catch (SqliteException ex)
        {
            // 其它连接正持有事务时可能失败；下次启动会再次尝试，数据本身已经安全收缩。
            _logger.LogWarning(ex, "收缩数据库文件失败，将在下次启动重试");
            return;
        }

        var newBytes = GetDatabaseSizeBytes(conn);
        _logger.LogInformation(
            "已收缩超长附件正文：Messages {Messages} 行，Attachments {Attachments} 行；数据库 {Old:F1} MB → {New:F1} MB",
            messageCount, attachmentCount, oldBytes / 1024.0 / 1024.0, newBytes / 1024.0 / 1024.0);
    }

    private static long GetDatabaseSizeBytes(SqliteConnection conn)
    {
        var pages = conn.ExecuteScalar<long>("PRAGMA page_count;");
        var pageSize = conn.ExecuteScalar<long>("PRAGMA page_size;");
        return pages * pageSize;
    }

    /// <summary>把历史超长的“附件正文”system 消息收缩到上限，保留开头与附件原始路径说明。</summary>
    private static int ShrinkOversizedMessages(SqliteConnection conn, int maxChars)
    {
        var rows = conn.Query<OversizedContentRow>(
            @"SELECT Id, Content FROM Messages
              WHERE Role = 'system'
                AND LENGTH(Content) > @MaxChars
                AND Content LIKE '用户上传了以下附件%'",
            new { MaxChars = maxChars }).ToList();
        if (rows.Count == 0) return 0;

        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
        {
            conn.Execute(
                "UPDATE Messages SET Content = @Content WHERE Id = @Id",
                new { Id = row.Id, Content = AttachmentContentProcessor.ClampForStorage(row.Content, maxChars) },
                tx);
        }
        tx.Commit();
        return rows.Count;
    }

    /// <summary>把历史超长的附件转换结果收缩到上限；完整文件仍在 blob 中。</summary>
    private static int ShrinkOversizedAttachments(SqliteConnection conn, int maxChars)
    {
        var rows = conn.Query<OversizedAttachmentRow>(
            @"SELECT Id, ConvertedMarkdown FROM Attachments
              WHERE LENGTH(COALESCE(ConvertedMarkdown, '')) > @MaxChars",
            new { MaxChars = maxChars }).ToList();
        if (rows.Count == 0) return 0;

        using var tx = conn.BeginTransaction();
        foreach (var row in rows)
        {
            conn.Execute(
                "UPDATE Attachments SET ConvertedMarkdown = @Markdown WHERE Id = @Id",
                new { Id = row.Id, Markdown = AttachmentContentProcessor.ClampForStorage(row.ConvertedMarkdown, maxChars) },
                tx);
        }
        tx.Commit();
        return rows.Count;
    }

    private static int RecomputeMessageLogicalDates(SqliteConnection conn)
    {
        var rows = conn.Query<LogicalDateRow>(
            "SELECT Id, CreatedAtUtc FROM Messages").ToList();
        if (rows.Count == 0) return 0;

        using var tx = conn.BeginTransaction();
        var count = 0;
        foreach (var row in rows)
        {
            if (!TryParseUtc(row.CreatedAtUtc, out var utc)) continue;
            conn.Execute(
                "UPDATE Messages SET LogicalDate = @LogicalDate WHERE Id = @Id",
                new { LogicalDate = LogicalDate.FromUtc(utc), row.Id }, tx);
            count++;
        }
        tx.Commit();
        return count;
    }

    private static int RecomputeTurnSummaryLogicalDates(SqliteConnection conn)
    {
        var rows = conn.Query<TurnSummaryLogicalDateRow>(
            "SELECT TurnId, CreatedAtUtc FROM TurnSummaries").ToList();
        if (rows.Count == 0) return 0;

        using var tx = conn.BeginTransaction();
        var count = 0;
        foreach (var row in rows)
        {
            if (!TryParseUtc(row.CreatedAtUtc, out var utc)) continue;
            conn.Execute(
                "UPDATE TurnSummaries SET LogicalDate = @LogicalDate WHERE TurnId = @TurnId",
                new { LogicalDate = LogicalDate.FromUtc(utc), row.TurnId }, tx);
            count++;
        }
        tx.Commit();
        return count;
    }

    private static bool TryParseUtc(string? value, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed))
            return false;

        utc = parsed.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : parsed.ToUniversalTime();
        return true;
    }

    private sealed class LogicalDateRow
    {
        public long Id { get; set; }
        public string CreatedAtUtc { get; set; } = string.Empty;
    }

    private sealed class OversizedContentRow
    {
        public long Id { get; set; }
        public string Content { get; set; } = string.Empty;
    }

    private sealed class OversizedAttachmentRow
    {
        public string Id { get; set; } = string.Empty;
        public string? ConvertedMarkdown { get; set; }
    }

    private sealed class TurnSummaryLogicalDateRow
    {
        public string TurnId { get; set; } = string.Empty;
        public string CreatedAtUtc { get; set; } = string.Empty;
    }

    private void AddReasoningContentColumn(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN ReasoningContent TEXT NOT NULL DEFAULT ''");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }
    }

    private void AddToolCallsJsonColumn(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN ToolCallsJson TEXT NOT NULL DEFAULT ''");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }
    }

    private void AddToolCallIdColumn(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN ToolCallId TEXT NOT NULL DEFAULT ''");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }
    }

    private void AddErrorMessageColumn(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN ErrorMessage TEXT NOT NULL DEFAULT ''");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }
    }

    /// <summary>消息版本化：标记当前激活版本，并把同一次提问的回复归入同一版本组。</summary>
    private void AddMessageVersionColumns(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN IsActive INTEGER NOT NULL DEFAULT 1");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }

        try
        {
            conn.Execute("ALTER TABLE Messages ADD COLUMN VersionGroupId TEXT");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }

        try
        {
            // 0 表示旧数据：加载时按插入顺序补全版本序号。
            conn.Execute("ALTER TABLE Messages ADD COLUMN VersionIndex INTEGER NOT NULL DEFAULT 0");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }

        // 索引必须在列迁移之后创建，兼容已存在的旧数据库。
        conn.Execute("CREATE INDEX IF NOT EXISTS IX_Messages_VersionGroupId ON Messages(VersionGroupId)");
    }

    /// <summary>任务跟进去重标记：记录最后一次主动跟进的 UTC 时间（按天去重）。</summary>
    private void AddLastFollowUpColumn(SqliteConnection conn)
    {
        try
        {
            conn.Execute("ALTER TABLE Tasks ADD COLUMN LastFollowUpUtc TEXT");
        }
        catch (SqliteException)
        {
            // 列已存在，忽略
        }
    }

    /// <summary>
    /// 一次性迁移：早期 Attachments 表以 MessageId 关联消息（且从未启用写入）。
    /// 现改为按 SessionId/TurnId 关联轮次，并新增 FileExtension/FileSize/ConvertedMarkdown 列。
    /// 由于旧表没有数据，直接重建；在 <see cref="CreateTablesSql"/> 建索引之前执行，避免索引引用不存在的列。
    /// </summary>
    private void MigrateAttachmentsTable(SqliteConnection conn)
    {
        var columns = conn.Query<string>("SELECT name FROM pragma_table_info('Attachments')").ToList();
        if (columns.Count == 0) return; // 表尚不存在
        if (!columns.Contains("MessageId", StringComparer.OrdinalIgnoreCase)) return; // 已是新结构

        conn.Execute("DROP TABLE Attachments;");
        _logger.LogInformation("已重建 Attachments 表（MessageId 结构 → SessionId/TurnId 结构）");
    }

    private const string CreateTablesSql = """
        CREATE TABLE IF NOT EXISTS Sessions (
            Id            TEXT PRIMARY KEY,
            Title         TEXT,
            CreatedAtUtc  TEXT NOT NULL,
            UpdatedAtUtc  TEXT NOT NULL,
            IsArchived    INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS IX_Sessions_UpdatedAtUtc ON Sessions(UpdatedAtUtc);

        CREATE TABLE IF NOT EXISTS Messages (
            Id            INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId     TEXT NOT NULL,
            TurnId        TEXT NOT NULL,
            Role          TEXT NOT NULL,
            Content       TEXT NOT NULL,
            ContentType   TEXT NOT NULL DEFAULT 'text',
            IsActive      INTEGER NOT NULL DEFAULT 1,
            VersionGroupId TEXT,
            VersionIndex  INTEGER NOT NULL DEFAULT 0,
            CreatedAtUtc  TEXT NOT NULL,
            LogicalDate   TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_Messages_TurnId_SessionId_LogicalDate
            ON Messages(TurnId, SessionId, LogicalDate);

        CREATE TABLE IF NOT EXISTS TurnSummaries (
            TurnId        TEXT PRIMARY KEY,
            SessionId     TEXT NOT NULL,
            TurnIndex     INTEGER NOT NULL,
            LogicalDate   TEXT NOT NULL,
            SummaryJson   TEXT NOT NULL,
            Model         TEXT,
            TokenCount    INTEGER,
            CreatedAtUtc  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_TurnSummaries_LogicalDate_SessionId
            ON TurnSummaries(LogicalDate, SessionId);

        -- 会话级上下文摘要：每版都保留，记录覆盖的轮次区间与来源消息，便于审计与追溯。
        CREATE TABLE IF NOT EXISTS SessionSummaries (
            Id                     INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId              TEXT NOT NULL,
            Version                INTEGER NOT NULL,
            SummaryJson            TEXT NOT NULL,
            CoveredFromTurnId      TEXT,
            CoveredToTurnId        TEXT,
            CoveredFromMessageId   INTEGER,
            CoveredToMessageId     INTEGER,
            SourceMessageIds       TEXT NOT NULL DEFAULT '[]',
            CoveredTurnCount       INTEGER NOT NULL DEFAULT 0,
            TokenCount             INTEGER,
            Model                  TEXT,
            BuildMode              TEXT,
            IsInvalidated          INTEGER NOT NULL DEFAULT 0,
            InvalidatedAtUtc       TEXT,
            CreatedAtUtc           TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS UX_SessionSummaries_SessionId_Version
            ON SessionSummaries(SessionId, Version);
        CREATE INDEX IF NOT EXISTS IX_SessionSummaries_SessionId
            ON SessionSummaries(SessionId, Version DESC);

        CREATE TABLE IF NOT EXISTS DiaryEntries (
            LogicalDate      TEXT PRIMARY KEY,
            Content          TEXT NOT NULL,
            Model            TEXT,
            SourceSessionIds TEXT,
            SourceTurnIds    TEXT,
            TokenCount       INTEGER,
            CreatedAtUtc     TEXT NOT NULL,
            UpdatedAtUtc     TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS DiaryDays (
            LogicalDate   TEXT PRIMARY KEY,
            Status        TEXT NOT NULL DEFAULT 'Pending',
            LastError     TEXT,
            UpdatedAtUtc  TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS Attachments (
            Id                TEXT PRIMARY KEY,
            SessionId         TEXT NOT NULL,
            TurnId            TEXT,
            FileName          TEXT NOT NULL,
            FileExtension     TEXT,
            FileSize          INTEGER,
            Sha256            TEXT,
            StoredPath        TEXT,
            ConvertedMarkdown TEXT,
            CreatedAtUtc      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_Attachments_SessionId ON Attachments(SessionId);
        CREATE INDEX IF NOT EXISTS IX_Attachments_TurnId ON Attachments(TurnId);
        CREATE INDEX IF NOT EXISTS IX_Attachments_Sha256 ON Attachments(Sha256);

        CREATE TABLE IF NOT EXISTS Tasks (
            Id                TEXT PRIMARY KEY,
            Title             TEXT NOT NULL,
            Notes             TEXT,
            DueAtUtc          TEXT,
            RemindAtUtc       TEXT,
            Status            TEXT NOT NULL DEFAULT 'pending',
            Priority          INTEGER NOT NULL DEFAULT 0,
            ReminderCount     INTEGER NOT NULL DEFAULT 0,
            LastRemindedAtUtc TEXT,
            LastFollowUpUtc   TEXT,
            CreatedAtUtc      TEXT NOT NULL,
            UpdatedAtUtc      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_Tasks_Status ON Tasks(Status);
        CREATE INDEX IF NOT EXISTS IX_Tasks_RemindAtUtc ON Tasks(RemindAtUtc);

        CREATE VIRTUAL TABLE IF NOT EXISTS DiaryFts USING fts5(
            LogicalDate UNINDEXED, Content, tokenize='trigram'
        );

        -- 普通 FTS5 表：用 DELETE 维护索引（旧的 'delete' 语法是给 external content 表用的，会报错）
        DROP TRIGGER IF EXISTS DiaryEntries_ai;
        DROP TRIGGER IF EXISTS DiaryEntries_ad;
        DROP TRIGGER IF EXISTS DiaryEntries_au;

        CREATE TRIGGER DiaryEntries_ai
            AFTER INSERT ON DiaryEntries
        BEGIN
            INSERT INTO DiaryFts(LogicalDate, Content)
            VALUES (new.LogicalDate, new.Content);
        END;

        CREATE TRIGGER DiaryEntries_ad
            AFTER DELETE ON DiaryEntries
        BEGIN
            DELETE FROM DiaryFts WHERE LogicalDate = old.LogicalDate;
        END;

        CREATE TRIGGER DiaryEntries_au
            AFTER UPDATE ON DiaryEntries
        BEGIN
            DELETE FROM DiaryFts WHERE LogicalDate = old.LogicalDate;
            INSERT INTO DiaryFts(LogicalDate, Content)
            VALUES (new.LogicalDate, new.Content);
        END;

        CREATE TABLE IF NOT EXISTS Facts (
            Id           INTEGER PRIMARY KEY AUTOINCREMENT,
            Key          TEXT NOT NULL UNIQUE,
            Value        TEXT NOT NULL,
            Confidence   REAL NOT NULL DEFAULT 1.0,
            SourceTurnId TEXT,
            CreatedAtUtc TEXT NOT NULL,
            UpdatedAtUtc TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_Facts_Key ON Facts(Key);

        -- 长期事实全文索引：使用普通 FTS5 表 + 触发器维护。
        -- 中文用 trigram 分词，支持 3 字及以上子串匹配；2 字关键词由仓储层用 LIKE 兜底。
        CREATE VIRTUAL TABLE IF NOT EXISTS FactsFts USING fts5(
            Key, Value, tokenize='trigram'
        );

        DROP TRIGGER IF EXISTS Facts_ai;
        DROP TRIGGER IF EXISTS Facts_ad;
        DROP TRIGGER IF EXISTS Facts_au;

        CREATE TRIGGER Facts_ai
            AFTER INSERT ON Facts
        BEGIN
            INSERT INTO FactsFts(rowid, Key, Value)
            VALUES (new.Id, new.Key, new.Value);
        END;

        CREATE TRIGGER Facts_ad
            AFTER DELETE ON Facts
        BEGIN
            DELETE FROM FactsFts WHERE rowid = old.Id;
        END;

        CREATE TRIGGER Facts_au
            AFTER UPDATE ON Facts
        BEGIN
            DELETE FROM FactsFts WHERE rowid = old.Id;
            INSERT INTO FactsFts(rowid, Key, Value)
            VALUES (new.Id, new.Key, new.Value);
        END;

        -- 回填已有事实（幂等）：首次升级或索引缺失时补齐。
        INSERT INTO FactsFts(rowid, Key, Value)
        SELECT Id, Key, Value FROM Facts
        WHERE Id NOT IN (SELECT rowid FROM FactsFts);

        -- 持久化的“始终允许”权限（仅记录允许记住的只读工具）
        CREATE TABLE IF NOT EXISTS ToolPermissions (
            ToolName     TEXT PRIMARY KEY,
            AllowedAtUtc TEXT NOT NULL
        );

        -- 工具执行审计日志
        CREATE TABLE IF NOT EXISTS ToolAuditLogs (
            Id                INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId         TEXT NOT NULL,
            ToolName          TEXT NOT NULL,
            ArgumentsSummary  TEXT,
            PermissionResult  TEXT NOT NULL, -- NotRequired / AllowOnce / AllowPersistent / Deny
            ExecutionResult   TEXT NOT NULL, -- Success / Failed / Denied / Timeout / Canceled
            ErrorMessage      TEXT,
            CreatedAtUtc      TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS IX_ToolAuditLogs_CreatedAtUtc ON ToolAuditLogs(CreatedAtUtc);
        """;
}