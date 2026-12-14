using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Quartz;

using TaskScheduler.Core;
using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Tests.Services;

/// <summary>
/// 验证 Quartz 3.18.1 存量 SQLite 数据库升级至 Quartz 4.10.0 时的自动幂等迁移能力。
/// </summary>
[TestFixture]
public class QuartzDatabaseMigrationTests
{
    private string _directory = null!;
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "QuartzMigration_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _dbPath = Path.Combine(_directory, "legacy_318.db");
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            try { Directory.Delete(_directory, true); } catch { }
        }
    }

    [Test]
    public async Task InitDb_MigratesLegacy318SchemaIdempotently_AndQuartz4StartsAndReadsLegacyTasks()
    {
        // 1. 构造真实的 3.18.1 旧版 SQLite 表结构与存量任务/日志数据
        CreateLegacy318Database(_dbPath);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = $"Data Source={_dbPath}",
                ["Instance"] = "QuartzMigrationTest"
            })
            .Build();

        var services = new ServiceCollection()
            .AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddTaskScheduler(configuration);

        await using var provider = services.BuildServiceProvider();

        // 2. 连续调用两次 InitDb()，验证幂等性、迁移前专属快照保留且不被二次创建或覆盖
        var dbFileName = Path.GetFileName(_dbPath);
        provider.InitDb();
        var backupFiles = Directory.GetFiles(_directory, $"{dbFileName}.pre-migration.*.bak");
        Assert.That(backupFiles, Has.Length.EqualTo(1));
        var backupPath = backupFiles[0];
        var backupWriteTimeAfterFirstInit = File.GetLastWriteTimeUtc(backupPath);

        provider.InitDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetFiles(_directory, $"{dbFileName}.pre-migration.*.bak"), Has.Length.EqualTo(1));
            Assert.That(File.GetLastWriteTimeUtc(backupPath), Is.EqualTo(backupWriteTimeAfterFirstInit));
        }

        await using (var backupConn = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly;Pooling=False"))
        {
            await backupConn.OpenAsync();
            var backupTriggerCols = await ReadColumnNamesAsync(backupConn, "QRTZ_TRIGGERS");
            await using var backupCmd = backupConn.CreateCommand();
            backupCmd.CommandText = """
                SELECT
                    (SELECT JOB_CLASS_NAME FROM QRTZ_JOB_DETAILS WHERE JOB_NAME='LegacyCronJob'),
                    (SELECT COUNT(*) FROM QRTZ_JOB_DETAILS);
                """;
            await using var backupReader = await backupCmd.ExecuteReaderAsync();
            Assert.That(await backupReader.ReadAsync(), Is.True);

            await using var quickCheckCmd = backupConn.CreateCommand();
            quickCheckCmd.CommandText = "PRAGMA quick_check;";
            var quickCheck = (string?)await quickCheckCmd.ExecuteScalarAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(quickCheck, Is.EqualTo("ok"));
                Assert.That(backupTriggerCols, Does.Not.Contain("RETRY_POLICY"));
                Assert.That(backupReader.GetString(0), Is.EqualTo("TaskScheduler.App.Jobs.CommandJob, TaskScheduler.App"));
                Assert.That(backupReader.GetInt64(1), Is.EqualTo(1));
            }
        }

        // 3. 验证旧索引/触发器已清理，新表/新列与旧类名迁移全部到位
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            var triggersCols = await ReadColumnNamesAsync(conn, "QRTZ_TRIGGERS");
            var firedCols = await ReadColumnNamesAsync(conn, "QRTZ_FIRED_TRIGGERS");
            var pausedGrpCols = await ReadColumnNamesAsync(conn, "QRTZ_PAUSED_TRIGGER_GRPS");
            var stateCols = await ReadColumnNamesAsync(conn, "QRTZ_SCHEDULER_STATE");
            var logCols = await ReadColumnNamesAsync(conn, "execution_logs");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(triggersCols, Does.Contain("PREFERRED_NODE"));
                Assert.That(triggersCols, Does.Contain("PREFERRED_NODE_AUTO"));
                Assert.That(triggersCols, Does.Contain("RETRY_POLICY"));
                Assert.That(triggersCols, Does.Contain("RETRY_ATTEMPT"));
                Assert.That(triggersCols, Does.Contain("CONTINUES_TRIGGER_NAME"));
                Assert.That(triggersCols, Does.Contain("MISFIRE_THRESHOLD"));
                Assert.That(triggersCols, Does.Contain("FIXED_DELAY"));
                Assert.That(firedCols, Does.Contain("PROGRESS"));
                Assert.That(firedCols, Does.Contain("RETRY_ATTEMPT"));
                Assert.That(pausedGrpCols, Does.Contain("PAUSE_REASON"));
                Assert.That(stateCols, Does.Contain("QUARTZ_VERSION"));
                Assert.That(logCols, Does.Contain("execution_request_id"));
                Assert.That(logCols, Does.Contain("task_instance_id"));
            }

            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='QRTZ_PAUSED_JOB_GRPS'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IDX_QRTZ_T_NFT_ST_MISFIRE'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='DELETE_SIMPLE_TRIGGER'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='QRTZ_DELETE_SIMPLE_TRIGGER'),
                    (SELECT JOB_CLASS_NAME FROM QRTZ_JOB_DETAILS WHERE JOB_NAME='LegacyCronJob');
                """;
            await using var reader = await checkCmd.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync(), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reader.GetInt64(0), Is.EqualTo(1));
                Assert.That(reader.GetInt64(1), Is.Zero);
                Assert.That(reader.GetInt64(2), Is.Zero);
                Assert.That(reader.GetInt64(3), Is.EqualTo(1));
                Assert.That(reader.GetString(4), Is.EqualTo("TaskScheduler.Core.Jobs.CommandJob, TaskScheduler.Core"));
            }
        }

        // 4. 启动 Quartz 4.10.0 调度器并读取/暂停/恢复存量任务
        var schedulerFactory = provider.GetRequiredService<ISchedulerFactory>();
        var scheduler = await schedulerFactory.GetScheduler();
        try
        {
            await SchedulerBootstrapService.StartSchedulerCoreAsync(provider, schedulerFactory, triggerStartupTasks: false);
            var taskService = provider.GetRequiredService<ITaskSchedulerService>();
            var tasks = await taskService.GetAllTasksAsync();

            Assert.That(tasks, Has.Count.EqualTo(1));
            var legacy = tasks[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(legacy.Name, Is.EqualTo("LegacyCronJob"));
                Assert.That(legacy.Group, Is.EqualTo("DEFAULT"));
                Assert.That(legacy.Triggers, Has.Count.EqualTo(1));
                Assert.That(legacy.Triggers[0].Type, Is.EqualTo(TriggerType.Cron));
                Assert.That(legacy.Triggers[0].CronExpression, Is.EqualTo("0 0 12 * * ?"));
            }

            await taskService.PauseTaskAsync("LegacyCronJob", "DEFAULT");
            var paused = await taskService.GetTaskAsync("LegacyCronJob", "DEFAULT");
            Assert.That(paused!.Triggers[0].State, Is.EqualTo(Core.Models.TriggerState.Paused));

            await taskService.ResumeTaskAsync("LegacyCronJob", "DEFAULT");
            var resumed = await taskService.GetTaskAsync("LegacyCronJob", "DEFAULT");
            Assert.That(resumed!.Triggers[0].State, Is.EqualTo(Core.Models.TriggerState.Normal));
        }
        finally
        {
            await scheduler.Shutdown(waitForJobsToComplete: false);
        }
    }

    [Test]
    public async Task InitDb_BlocksMigrationWithoutMutatingLegacySchema_WhenStoredCronExpressionIsInvalidForQuartz4()
    {
        const string invalidCron = "0 0/0 12 * * ?";
        CreateLegacy318Database(_dbPath, invalidCron);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = $"Data Source={_dbPath}",
                ["Instance"] = "QuartzMigrationTest"
            })
            .Build();

        var services = new ServiceCollection()
            .AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddTaskScheduler(configuration);

        await using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.InitDb());

        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        var triggersCols = await ReadColumnNamesAsync(conn, "QRTZ_TRIGGERS");

        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='QRTZ_PAUSED_JOB_GRPS'),
                (SELECT JOB_CLASS_NAME FROM QRTZ_JOB_DETAILS WHERE JOB_NAME='LegacyCronJob');
            """;
        await using var reader = await checkCmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("DEFAULT.LegacyCronJob_trigger"));
            Assert.That(ex.Message, Does.Contain(invalidCron));
            Assert.That(Directory.GetFiles(_directory, "*.bak"), Is.Empty);
            Assert.That(triggersCols, Does.Not.Contain("PREFERRED_NODE"));
            Assert.That(reader.GetInt64(0), Is.Zero);
            Assert.That(reader.GetString(1), Is.EqualTo("TaskScheduler.App.Jobs.CommandJob, TaskScheduler.App"));
        }
    }

    [Test]
    public void InitDb_DoesNotCreateMigrationBackup_WhenDatabaseIsFresh()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = $"Data Source={_dbPath}",
                ["Instance"] = "QuartzFreshTest"
            })
            .Build();

        var services = new ServiceCollection()
            .AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddTaskScheduler(configuration);

        using var provider = services.BuildServiceProvider();
        provider.InitDb();

        Assert.That(Directory.GetFiles(_directory, "*.bak"), Is.Empty);
    }

    [Test]
    public async Task InitDb_CreatesDedicatedValidBackup_WhenStaleBackupExistsAndPartialSchemaHasRetryPolicy()
    {
        CreateLegacy318Database(_dbPath);
        await using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            // 模拟不完整 Quartz 4.0 库：已有 RETRY_POLICY 列，但仍缺少 FIXED_DELAY 等其余迁移项
            cmd.CommandText = "ALTER TABLE QRTZ_TRIGGERS ADD COLUMN RETRY_POLICY NVARCHAR(250) NULL;";
            await cmd.ExecuteNonQueryAsync();
        }

        // 预先放置一个损坏的旧备份文件，验证迁移不会因同名旧文件存在而跳过本次真实备份
        var staleBackupPath = $"{_dbPath}.pre-quartz4.bak";
        await File.WriteAllTextAsync(staleBackupPath, "corrupted-stale-backup");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = $"Data Source={_dbPath}",
                ["Instance"] = "QuartzPartialMigrationTest"
            })
            .Build();

        var services = new ServiceCollection()
            .AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddTaskScheduler(configuration);

        await using var provider = services.BuildServiceProvider();
        provider.InitDb();

        var dbFileName = Path.GetFileName(_dbPath);
        var migrationBackups = Directory.GetFiles(_directory, $"{dbFileName}.pre-migration.*.bak");
        Assert.That(migrationBackups, Has.Length.EqualTo(1));

        await using (var backupConn = new SqliteConnection($"Data Source={migrationBackups[0]};Mode=ReadOnly;Pooling=False"))
        {
            await backupConn.OpenAsync();
            var backupCols = await ReadColumnNamesAsync(backupConn, "QRTZ_TRIGGERS");
            await using var checkCmd = backupConn.CreateCommand();
            checkCmd.CommandText = "PRAGMA quick_check;";
            var quickCheck = (string?)await checkCmd.ExecuteScalarAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(quickCheck, Is.EqualTo("ok"));
                Assert.That(backupCols, Does.Contain("RETRY_POLICY"));
                Assert.That(backupCols, Does.Not.Contain("FIXED_DELAY"));
            }
        }

        await using var liveConn = new SqliteConnection($"Data Source={_dbPath};Mode=ReadOnly;Pooling=False");
        await liveConn.OpenAsync();
        var liveCols = await ReadColumnNamesAsync(liveConn, "QRTZ_TRIGGERS");
        Assert.That(liveCols, Does.Contain("FIXED_DELAY"));
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(SqliteConnection conn, string table)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            cols.Add(reader.GetString(1));
        }
        return cols;
    }

    private static void CreateLegacy318Database(string dbPath, string cronExpression = "0 0 12 * * ?")
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE QRTZ_JOB_DETAILS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                JOB_NAME NVARCHAR(150) NOT NULL,
                JOB_GROUP NVARCHAR(150) NOT NULL,
                DESCRIPTION NVARCHAR(250) NULL,
                JOB_CLASS_NAME NVARCHAR(250) NOT NULL,
                IS_DURABLE BIT NOT NULL,
                IS_NONCONCURRENT BIT NOT NULL,
                IS_UPDATE_DATA BIT NOT NULL,
                REQUESTS_RECOVERY BIT NOT NULL,
                JOB_DATA BLOB NULL,
                PRIMARY KEY (SCHED_NAME,JOB_NAME,JOB_GROUP)
            );
            CREATE TABLE QRTZ_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                JOB_NAME NVARCHAR(150) NOT NULL,
                JOB_GROUP NVARCHAR(150) NOT NULL,
                DESCRIPTION NVARCHAR(250) NULL,
                NEXT_FIRE_TIME BIGINT NULL,
                PREV_FIRE_TIME BIGINT NULL,
                PRIORITY INTEGER NULL,
                TRIGGER_STATE NVARCHAR(16) NOT NULL,
                TRIGGER_TYPE NVARCHAR(8) NOT NULL,
                START_TIME BIGINT NOT NULL,
                END_TIME BIGINT NULL,
                CALENDAR_NAME NVARCHAR(200) NULL,
                MISFIRE_INSTR INTEGER NULL,
                MISFIRE_ORIG_FIRE_TIME INTEGER NULL,
                EXECUTION_GROUP NVARCHAR(200) NULL,
                JOB_DATA BLOB NULL,
                PRIMARY KEY (SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP),
                FOREIGN KEY (SCHED_NAME,JOB_NAME,JOB_GROUP) REFERENCES QRTZ_JOB_DETAILS(SCHED_NAME,JOB_NAME,JOB_GROUP)
            );
            CREATE TABLE QRTZ_SIMPLE_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                REPEAT_COUNT BIGINT NOT NULL,
                REPEAT_INTERVAL BIGINT NOT NULL,
                TIMES_TRIGGERED BIGINT NOT NULL,
                PRIMARY KEY (SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP)
            );
            CREATE TRIGGER DELETE_SIMPLE_TRIGGER DELETE ON QRTZ_TRIGGERS
            BEGIN
                DELETE FROM QRTZ_SIMPLE_TRIGGERS WHERE SCHED_NAME=OLD.SCHED_NAME AND TRIGGER_NAME=OLD.TRIGGER_NAME AND TRIGGER_GROUP=OLD.TRIGGER_GROUP;
            END;
            CREATE TABLE QRTZ_CRON_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                CRON_EXPRESSION NVARCHAR(250) NOT NULL,
                TIME_ZONE_ID NVARCHAR(80),
                PRIMARY KEY (SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP)
            );
            CREATE TABLE QRTZ_SIMPROP_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                STR_PROP_1 NVARCHAR(512) NULL,
                TIME_ZONE_ID NVARCHAR(80) NULL,
                PRIMARY KEY (SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP)
            );
            CREATE TABLE QRTZ_BLOB_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                BLOB_DATA BLOB NULL,
                PRIMARY KEY (SCHED_NAME,TRIGGER_NAME,TRIGGER_GROUP)
            );
            CREATE TABLE QRTZ_CALENDARS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                CALENDAR_NAME NVARCHAR(200) NOT NULL,
                CALENDAR BLOB NOT NULL,
                PRIMARY KEY (SCHED_NAME,CALENDAR_NAME)
            );
            CREATE TABLE QRTZ_PAUSED_TRIGGER_GRPS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                PRIMARY KEY (SCHED_NAME,TRIGGER_GROUP)
            );
            CREATE TABLE QRTZ_FIRED_TRIGGERS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                ENTRY_ID NVARCHAR(140) NOT NULL,
                TRIGGER_NAME NVARCHAR(150) NOT NULL,
                TRIGGER_GROUP NVARCHAR(150) NOT NULL,
                INSTANCE_NAME NVARCHAR(200) NOT NULL,
                FIRED_TIME BIGINT NOT NULL,
                SCHED_TIME BIGINT NOT NULL,
                PRIORITY INTEGER NOT NULL,
                STATE NVARCHAR(16) NOT NULL,
                JOB_NAME NVARCHAR(150) NULL,
                JOB_GROUP NVARCHAR(150) NULL,
                IS_NONCONCURRENT BIT NULL,
                REQUESTS_RECOVERY BIT NULL,
                EXECUTION_GROUP NVARCHAR(200) NULL,
                PRIMARY KEY (SCHED_NAME,ENTRY_ID)
            );
            CREATE TABLE QRTZ_SCHEDULER_STATE (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                INSTANCE_NAME NVARCHAR(200) NOT NULL,
                LAST_CHECKIN_TIME BIGINT NOT NULL,
                CHECKIN_INTERVAL BIGINT NOT NULL,
                PRIMARY KEY (SCHED_NAME,INSTANCE_NAME)
            );
            CREATE TABLE QRTZ_LOCKS (
                SCHED_NAME NVARCHAR(120) NOT NULL,
                LOCK_NAME NVARCHAR(40) NOT NULL,
                PRIMARY KEY (SCHED_NAME,LOCK_NAME)
            );
            CREATE INDEX IDX_QRTZ_T_NFT_ST_MISFIRE ON QRTZ_TRIGGERS(SCHED_NAME,MISFIRE_INSTR,NEXT_FIRE_TIME,TRIGGER_STATE);
            CREATE TABLE execution_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                job_name NVARCHAR(150) NOT NULL,
                job_group NVARCHAR(150) NOT NULL,
                start_time DATETIME NOT NULL,
                end_time DATETIME,
                duration_ms INTEGER,
                exit_code INTEGER,
                status NVARCHAR(20) NOT NULL,
                output TEXT,
                error TEXT,
                remark NVARCHAR(500)
            );
            """;
        cmd.ExecuteNonQuery();

        // 写入一条带旧版类名与 JSON 属性的 Cron 任务
        var jobDataBytes = Encoding.UTF8.GetBytes("""{"Command":"{\"Name\":\"Legacy\",\"Type\":\"PowerShell\",\"Command\":\"Write-Output 1\"}"}""");
        var startTicks = DateTimeOffset.UtcNow.AddDays(-1).UtcTicks;
        var nextTicks = DateTimeOffset.UtcNow.AddHours(1).UtcTicks;

        using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO QRTZ_JOB_DETAILS (SCHED_NAME, JOB_NAME, JOB_GROUP, DESCRIPTION, JOB_CLASS_NAME, IS_DURABLE, IS_NONCONCURRENT, IS_UPDATE_DATA, REQUESTS_RECOVERY, JOB_DATA)
            VALUES ('QuartzScheduler', 'LegacyCronJob', 'DEFAULT', '旧版存量任务', 'TaskScheduler.App.Jobs.CommandJob, TaskScheduler.App', 1, 1, 0, 0, @jobData);

            INSERT INTO QRTZ_TRIGGERS (SCHED_NAME, TRIGGER_NAME, TRIGGER_GROUP, JOB_NAME, JOB_GROUP, TRIGGER_STATE, TRIGGER_TYPE, START_TIME, NEXT_FIRE_TIME, MISFIRE_INSTR)
            VALUES ('QuartzScheduler', 'LegacyCronJob_trigger', 'DEFAULT', 'LegacyCronJob', 'DEFAULT', 'WAITING', 'CRON', @startTicks, @nextTicks, 1);

            INSERT INTO QRTZ_CRON_TRIGGERS (SCHED_NAME, TRIGGER_NAME, TRIGGER_GROUP, CRON_EXPRESSION, TIME_ZONE_ID)
            VALUES ('QuartzScheduler', 'LegacyCronJob_trigger', 'DEFAULT', @cron, 'UTC');
            """;
        insert.Parameters.AddWithValue("@jobData", jobDataBytes);
        insert.Parameters.AddWithValue("@startTicks", startTicks);
        insert.Parameters.AddWithValue("@nextTicks", nextTicks);
        insert.Parameters.AddWithValue("@cron", cronExpression);
        insert.ExecuteNonQuery();
    }
}
