using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using TaskScheduler.Core.Services;
using TaskScheduler.Infra.Helpers;

namespace TaskScheduler.Core;

public static partial class ServiceProviderExtensions
{
    public static void InitDb(this IServiceProvider serviceProvider)
    {
        var assembly = typeof(ServiceProviderExtensions).Assembly;
        var sqlText = AssemblyHelper.ReadEmbeddedResource(assembly, "Resources.tables_sqlite.sql");

        if (string.IsNullOrEmpty(sqlText))
        {
            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DatabaseInit");
            logger?.LogWarning("嵌入 SQL 资源 'tables_sqlite.sql' 为空或未找到，业务表将不会被初始化");
            return;
        }

        var dbProvider = serviceProvider.GetRequiredService<DatabaseProvider>();
        CreateDatabase(dbProvider.ConnectionString, sqlText, serviceProvider);
    }

    private static void CreateDatabase(string connectionString, string sqlText, IServiceProvider serviceProvider)
    {
        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();

            // 迁移前先校验存量 Cron 表达式：Quartz 4 会拒绝部分旧版允许的畸形表达式，
            // 若发现不兼容项则在改写任何表结构前阻断并报告，避免升级出半迁移或无法调度的库。
            ValidateStoredCronExpressions(connection, serviceProvider);

            // 仅在检测到存量数据库存在待执行的结构或数据迁移时，创建本次迁移专属快照备份。
            BackupBeforeMigrationIfNeeded(connection, sqlText, serviceProvider);

            // 启用 WAL 模式以支持桌面端 App 与 CLI 并发读写访问，并迁移历史 JobType 名称
            var initAndMigrateSql = $"""
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                {sqlText}
                UPDATE QRTZ_JOB_DETAILS
                SET JOB_CLASS_NAME = 'TaskScheduler.Core.Jobs.CommandJob, TaskScheduler.Core'
                WHERE JOB_CLASS_NAME LIKE 'TaskScheduler.App.Jobs.CommandJob%';
                """;

            using var command = new SqliteCommand(initAndMigrateSql, connection);
            command.ExecuteNonQuery();
            // 旧数据库的 CREATE TABLE IF NOT EXISTS 不会添加列，必须单独迁移。
            using var transaction = connection.BeginTransaction(deferred: false);
            MigrateTables(connection, transaction);
            ExecuteNonQuery(connection, transaction,
                "CREATE INDEX IF NOT EXISTS idx_exec_request ON execution_logs(execution_request_id,task_instance_id)");
            transaction.Commit();
        }
        catch (SqliteException ex)
        {
            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DatabaseInit");
            logger?.LogError(ex, "Failed to initialize database");
            throw;
        }
    }

    private static void ValidateStoredCronExpressions(SqliteConnection connection, IServiceProvider serviceProvider)
    {
        using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='QRTZ_CRON_TRIGGERS' LIMIT 1;";
            if (existsCmd.ExecuteScalar() == null)
            {
                return;
            }
        }

        var invalidTriggers = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT TRIGGER_GROUP, TRIGGER_NAME, CRON_EXPRESSION FROM QRTZ_CRON_TRIGGERS ORDER BY TRIGGER_GROUP, TRIGGER_NAME;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var group = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var expr = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                if (!CronExpression.TryParse(expr, out _))
                {
                    invalidTriggers.Add($"[{group}.{name}] '{expr}'");
                }
            }
        }

        if (invalidTriggers.Count > 0)
        {
            var message = $"检测到 {invalidTriggers.Count} 个不兼容 Quartz 4 的存量 Cron 触发器，已阻止数据库迁移：{string.Join("; ", invalidTriggers)}。请先修复或清理这些表达式后再升级启动。";
            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DatabaseInit");
            logger?.LogError("{Message}", message);
            throw new InvalidOperationException(message);
        }
    }

    [GeneratedRegex(@"\bCREATE\s+(TABLE|INDEX|TRIGGER)\s+IF\s+NOT\s+EXISTS\s+([A-Za-z0-9_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIfNotExistsRegex();

    private static readonly (string TableName, (string Name, string Definition)[] Columns)[] RequiredColumnMigrations =
    [
        ("QRTZ_TRIGGERS",
        [
            ("MISFIRE_ORIG_FIRE_TIME", "INTEGER NULL"),
            ("EXECUTION_GROUP", "NVARCHAR(200) NULL"),
            ("PREFERRED_NODE", "NVARCHAR(200) NULL"),
            ("PREFERRED_NODE_AUTO", "BIT NOT NULL DEFAULT 0"),
            ("RETRY_POLICY", "NVARCHAR(250) NULL"),
            ("RETRY_ATTEMPT", "INTEGER NULL"),
            ("CONTINUES_TRIGGER_NAME", "NVARCHAR(150) NULL"),
            ("CONTINUES_TRIGGER_GROUP", "NVARCHAR(150) NULL"),
            ("CONTINUATION_CONDITION", "INTEGER NULL"),
            ("OVERLAP_POLICY", "INTEGER NULL"),
            ("PAUSE_REASON", "NVARCHAR(250) NULL"),
            ("PAUSED_BY", "NVARCHAR(200) NULL"),
            ("PAUSED_AT", "BIGINT NULL"),
            ("MISFIRE_THRESHOLD", "BIGINT NULL"),
            ("FIXED_DELAY", "BIT NULL")
        ]),
        ("QRTZ_PAUSED_TRIGGER_GRPS",
        [
            ("PAUSE_REASON", "NVARCHAR(250) NULL"),
            ("PAUSED_BY", "NVARCHAR(200) NULL"),
            ("PAUSED_AT", "BIGINT NULL")
        ]),
        ("QRTZ_FIRED_TRIGGERS",
        [
            ("EXECUTION_GROUP", "NVARCHAR(200) NULL"),
            ("PROGRESS", "INTEGER NULL"),
            ("PROGRESS_MESSAGE", "NVARCHAR(250) NULL"),
            ("INTERRUPT_REQUESTED_TIME", "BIGINT NULL"),
            ("OCCURRENCE_TIME", "BIGINT NULL"),
            ("RETRY_ATTEMPT", "INTEGER NULL")
        ]),
        ("QRTZ_SCHEDULER_STATE",
        [
            ("QUARTZ_VERSION", "NVARCHAR(20) NULL")
        ]),
        ("execution_logs",
        [
            ("execution_request_id", "TEXT"),
            ("task_instance_id", "TEXT")
        ])
    ];

    private static readonly string[] LegacyDropTriggers =
    [
        "DELETE_SIMPLE_TRIGGER",
        "DELETE_SIMPROP_TRIGGER",
        "DELETE_CRON_TRIGGER",
        "DELETE_BLOB_TRIGGER"
    ];

    private static void BackupBeforeMigrationIfNeeded(SqliteConnection connection, string sqlText, IServiceProvider serviceProvider)
    {
        var dbPath = connection.DataSource;
        if (string.IsNullOrWhiteSpace(dbPath)
            || dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(dbPath)
            || !NeedsDatabaseMigration(connection, sqlText))
        {
            return;
        }

        // 每次迁移使用独立时间戳备份路径，避免受历史残留/损坏或异库备份文件干扰。
        var backupPath = $"{dbPath}.pre-migration.{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}.bak";
        if (File.Exists(backupPath))
        {
            throw new IOException($"迁移前备份目标文件已存在，无法确保快照隔离，已中止迁移: {backupPath}");
        }

        var tempBackupPath = $"{backupPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var backupConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = tempBackupPath,
                Pooling = false
            }.ToString();

            using (var backupConnection = new SqliteConnection(backupConnectionString))
            {
                backupConnection.Open();
                connection.BackupDatabase(backupConnection);

                using var checkCmd = backupConnection.CreateCommand();
                checkCmd.CommandText = "PRAGMA quick_check;";
                var checkResult = checkCmd.ExecuteScalar()?.ToString();
                if (!string.Equals(checkResult, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"迁移前数据库快照完整性校验失败: {checkResult ?? "<null>"}");
                }
            }

            File.Move(tempBackupPath, backupPath, overwrite: false);

            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DatabaseInit");
            if (logger?.IsEnabled(LogLevel.Information) == true)
            {
                logger.LogInformation("检测到存量数据库需要迁移，已创建快照备份: {BackupPath}", backupPath);
            }
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(tempBackupPath);

            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger("DatabaseInit");
            if (logger?.IsEnabled(LogLevel.Error) == true)
            {
                logger.LogError(ex, "数据库迁移前创建快照备份失败: {BackupPath}", backupPath);
            }
            throw;
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // 忽略临时备份文件清理失败，避免掩盖主流程状态或原始异常。
        }
    }

    private static bool NeedsDatabaseMigration(SqliteConnection connection, string sqlText)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var triggers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var masterCmd = connection.CreateCommand())
        {
            masterCmd.CommandText = "SELECT type, name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND type IN ('table', 'index', 'trigger');";
            using var reader = masterCmd.ExecuteReader();
            while (reader.Read())
            {
                var type = reader.GetString(0);
                var name = reader.GetString(1);
                if (string.Equals(type, "table", StringComparison.OrdinalIgnoreCase)) tables.Add(name);
                else if (string.Equals(type, "index", StringComparison.OrdinalIgnoreCase)) indexes.Add(name);
                else if (string.Equals(type, "trigger", StringComparison.OrdinalIgnoreCase)) triggers.Add(name);
            }
        }

        // 全新空库尚未建表，无需创建迁移前快照。
        if (tables.Count == 0)
        {
            return false;
        }

        foreach (Match match in CreateIfNotExistsRegex().Matches(sqlText))
        {
            var objectType = match.Groups[1].Value;
            var objectName = match.Groups[2].Value;
            var exists = objectType.ToUpperInvariant() switch
            {
                "TABLE" => tables.Contains(objectName),
                "INDEX" => indexes.Contains(objectName),
                "TRIGGER" => triggers.Contains(objectName),
                _ => true
            };

            if (!exists)
            {
                return true;
            }
        }

        if (!indexes.Contains("idx_exec_request")
            || indexes.Contains("IDX_QRTZ_T_NFT_ST_MISFIRE")
            || LegacyDropTriggers.Any(triggers.Contains))
        {
            return true;
        }

        foreach (var (tableName, requiredColumns) in RequiredColumnMigrations)
        {
            if (!tables.Contains(tableName))
            {
                return true;
            }

            var existingColumns = ReadTableColumnNames(connection, null, tableName);
            if (requiredColumns.Any(col => !existingColumns.Contains(col.Name)))
            {
                return true;
            }
        }

        using (var dataCmd = connection.CreateCommand())
        {
            dataCmd.CommandText = """
                SELECT
                    EXISTS(SELECT 1 FROM QRTZ_JOB_DETAILS WHERE JOB_CLASS_NAME LIKE 'TaskScheduler.App.Jobs.CommandJob%'),
                    EXISTS(SELECT 1 FROM QRTZ_TRIGGERS WHERE PRIORITY IS NULL);
                """;
            using var reader = dataCmd.ExecuteReader();
            if (reader.Read() && (reader.GetInt64(0) > 0 || reader.GetInt64(1) > 0))
            {
                return true;
            }
        }

        return false;
    }

    private static void MigrateTables(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var (tableName, columns) in RequiredColumnMigrations)
        {
            EnsureColumnsExist(connection, transaction, tableName, columns);
        }

        // 清理 Quartz 3.x 旧索引与无前缀触发器名，避免与 Quartz 4.x QRTZ_DELETE_* 重复触发；
        // 并为历史遗留的 NULL PRIORITY 补齐默认值 5（Quartz 4 ReadTriggerHeader 强读 PRIORITY）
        ExecuteNonQuery(connection, transaction, """
            UPDATE QRTZ_TRIGGERS SET PRIORITY = 5 WHERE PRIORITY IS NULL;
            DROP INDEX IF EXISTS IDX_QRTZ_T_NFT_ST_MISFIRE;
            DROP TRIGGER IF EXISTS DELETE_SIMPLE_TRIGGER;
            DROP TRIGGER IF EXISTS DELETE_SIMPROP_TRIGGER;
            DROP TRIGGER IF EXISTS DELETE_CRON_TRIGGER;
            DROP TRIGGER IF EXISTS DELETE_BLOB_TRIGGER;
            """);
    }

    private static void EnsureColumnsExist(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        IReadOnlyList<(string Name, string Definition)> columns)
    {
        var existing = ReadTableColumnNames(connection, transaction, tableName);

        foreach (var (name, definition) in columns)
        {
            if (existing.Contains(name)) continue;
            ExecuteNonQuery(connection, transaction, $"ALTER TABLE {tableName} ADD COLUMN {name} {definition}");
        }
    }

    private static HashSet<string> ReadTableColumnNames(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string tableName)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var info = connection.CreateCommand();
        info.Transaction = transaction;
        info.CommandText = $"PRAGMA table_info({tableName})";
        using var reader = info.ExecuteReader();
        while (reader.Read()) existing.Add(reader.GetString(1));
        return existing;
    }

    private static void ExecuteNonQuery(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
