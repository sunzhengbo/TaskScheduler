using Microsoft.Data.Sqlite;
using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

/// <summary>
/// 执行日志服务实现（基于 SQLite）
/// </summary>
public class ExecutionLogService(DatabaseProvider db, IIpcSyncService? ipcSyncService = null) : IExecutionLogService
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task RecordExecutionAsync(ExecutionLog log, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
            var conn = pooled.Connection;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """

                                              INSERT INTO execution_logs (job_name, job_group, start_time, end_time, duration_ms, exit_code, status, output, error, remark, execution_request_id, task_instance_id)
                                              VALUES (@name, @group, @start, @end, @dur, @exit, @status, @output, @error, @remark, @request, @instance)
                              """;
            cmd.Parameters.AddWithValue("@name", log.JobName);
            cmd.Parameters.AddWithValue("@group", log.JobGroup);
            cmd.Parameters.AddWithValue("@start", log.StartTime);
            cmd.Parameters.AddWithValue("@end", (object?)log.EndTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@dur", (object?)log.DurationMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@exit", (object?)log.ExitCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@status", log.Status.ToString());
            cmd.Parameters.AddWithValue("@output", (object?)log.Output ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@error", (object?)log.Error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@remark", (object?)log.Remark ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@request", (object?)log.ExecutionRequestId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@instance", (object?)log.TaskInstanceId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        if (ipcSyncService != null)
        {
            await ipcSyncService.NotifyAsync(SyncEventType.LogsChanged, log.JobName, log.JobGroup, ct: ct).ConfigureAwait(false);
        }
    }

    public async Task<ExecutionLog?> GetLogByIdAsync(int id, CancellationToken ct = default)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          SELECT id, job_name, job_group, start_time, end_time, duration_ms, exit_code, status, output, error, remark, execution_request_id, task_instance_id
                          FROM execution_logs
                          WHERE id = @id
                          LIMIT 1
                          """;
        cmd.Parameters.AddWithValue("@id", id);
        var logs = await ReadLogsAsync(cmd, ct).ConfigureAwait(false);
        return logs.Count > 0 ? logs[0] : null;
    }

    public async Task<IReadOnlyList<ExecutionLog>> GetLogsAsync(string? jobName, string? jobGroup,
        string? status, int page, int pageSize, CancellationToken ct = default, string? searchKeyword = null)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();

        var where = BuildWhereClause(cmd, jobName, jobGroup, status, searchKeyword);
        cmd.CommandText = $"""

                                       SELECT id, job_name, job_group, start_time, end_time, duration_ms, exit_code, status, output, error, remark, execution_request_id, task_instance_id
                                       FROM execution_logs {where}
                                       ORDER BY start_time DESC
                                       LIMIT @limit OFFSET @offset
                           """;
        cmd.Parameters.AddWithValue("@limit", pageSize);
        cmd.Parameters.AddWithValue("@offset", (page - 1) * pageSize);

        return await ReadLogsAsync(cmd, ct).ConfigureAwait(false);
    }

    public async Task<int> GetLogCountAsync(string? jobName, string? jobGroup,
        string? status, CancellationToken ct = default, string? searchKeyword = null)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();

        var where = BuildWhereClause(cmd, jobName, jobGroup, status, searchKeyword);
        cmd.CommandText = $"SELECT COUNT(*) FROM execution_logs {where}";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    public async Task<TaskStatistics> GetStatisticsAsync(string jobName, string jobGroup,
        CancellationToken ct = default)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;

        var stats = new TaskStatistics { JobName = jobName, JobGroup = jobGroup };

        // 累计统计
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """

                                              SELECT COUNT(*) AS total,
                                                     COALESCE(SUM(CASE WHEN status='Success' THEN 1 ELSE 0 END), 0) AS success,
                                                     COALESCE(SUM(CASE WHEN status='Failed' THEN 1 ELSE 0 END), 0) AS fail,
                                                     AVG(CASE WHEN duration_ms IS NOT NULL THEN duration_ms END) AS avg_dur
                                              FROM execution_logs
                                              WHERE job_name=@name AND job_group=@group
                              """;
            cmd.Parameters.AddWithValue("@name", jobName);
            cmd.Parameters.AddWithValue("@group", jobGroup);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                stats.TotalExecutions = reader.GetInt32(0);
                stats.SuccessCount = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                stats.FailCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                stats.AverageDurationMs = reader.IsDBNull(3) ? 0 : Convert.ToInt64(reader.GetDouble(3));
            }
        }

        // 最近一次执行
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """

                                              SELECT start_time, status, duration_ms
                                              FROM execution_logs
                                              WHERE job_name=@name AND job_group=@group
                                              ORDER BY start_time DESC LIMIT 1
                              """;
            cmd.Parameters.AddWithValue("@name", jobName);
            cmd.Parameters.AddWithValue("@group", jobGroup);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                stats.LastExecutionTime = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc).ToLocalTime();
                stats.LastStatus = Enum.Parse<ExecutionStatus>(reader.GetString(1));
                stats.LastDurationMs = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            }
        }

        // 连续失败次数
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """

                                              SELECT status FROM execution_logs
                                              WHERE job_name=@name AND job_group=@group
                                              ORDER BY start_time DESC
                                              LIMIT 1000
                              """;
            cmd.Parameters.AddWithValue("@name", jobName);
            cmd.Parameters.AddWithValue("@group", jobGroup);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var consecutive = 0;
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetString(0) == "Failed")
                    consecutive++;
                else
                    break;
            }

            stats.ConsecutiveFailures = consecutive;
        }

        return stats;
    }

    public async Task<DashboardStats> GetDashboardStatsAsync(CancellationToken ct = default)
    {
        var stats = new DashboardStats();

        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """

                                      SELECT
                                          COUNT(DISTINCT job_name || '.' || job_group) AS total_jobs,
                                          COUNT(DISTINCT CASE WHEN status='Failed' AND start_time > datetime('now', '-1 day')
                                              THEN job_name || '.' || job_group END) AS failed_jobs
                                      FROM execution_logs
                          """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            stats.TotalCount = reader.GetInt32(0);
            stats.FailedCount = reader.GetInt32(1);
        }

        return stats;
    }

    public async Task<IReadOnlyList<ExecutionLog>> GetRecentLogsAsync(int count, CancellationToken ct = default)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """

                                      SELECT id, job_name, job_group, start_time, end_time, duration_ms, exit_code, status, output, error, remark, execution_request_id, task_instance_id
                                      FROM execution_logs
                                      ORDER BY start_time DESC
                                      LIMIT @count
                          """;
        cmd.Parameters.AddWithValue("@count", count);
        return await ReadLogsAsync(cmd, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, ExecutionLog>> GetLatestLogsForAllTasksAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, ExecutionLog>(StringComparer.OrdinalIgnoreCase);
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          SELECT e.id, e.job_name, e.job_group, e.start_time, e.end_time, e.duration_ms, e.exit_code, e.status, e.output, e.error, e.remark, e.execution_request_id, e.task_instance_id
                          FROM execution_logs e
                          INNER JOIN (
                              SELECT MAX(id) AS max_id
                              FROM execution_logs
                              GROUP BY job_name, job_group
                          ) m ON e.id = m.max_id
                          """;

        var logs = await ReadLogsAsync(cmd, ct).ConfigureAwait(false);
        foreach (var log in logs)
        {
            result[$"{log.JobGroup}.{log.JobName}"] = log;
        }

        return result;
    }

    public async Task<ExecutionLog?> GetLatestLogAsync(string jobName, string jobGroup, CancellationToken ct = default)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        var conn = pooled.Connection;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          SELECT id, job_name, job_group, start_time, end_time, duration_ms, exit_code, status, output, error, remark, execution_request_id, task_instance_id
                          FROM execution_logs
                          WHERE job_name = @name AND job_group = @group
                          ORDER BY start_time DESC
                          LIMIT 1
                          """;
        cmd.Parameters.AddWithValue("@name", jobName);
        cmd.Parameters.AddWithValue("@group", jobGroup);
        var logs = await ReadLogsAsync(cmd, ct).ConfigureAwait(false);
        return logs.Count > 0 ? logs[0] : null;
    }

    public async Task<ExecutionLog?> GetByRequestAsync(string requestId, string? instanceId = null, CancellationToken ct = default)
    {
        await using var pooled = await db.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = pooled.Connection.CreateCommand();
        command.CommandText = "SELECT id,job_name,job_group,start_time,end_time,duration_ms,exit_code,status,output,error,remark,execution_request_id,task_instance_id FROM execution_logs WHERE execution_request_id=@r AND (@i IS NULL OR task_instance_id=@i) ORDER BY id DESC LIMIT 1";
        command.Parameters.AddWithValue("@r", requestId);
        command.Parameters.AddWithValue("@i", (object?)instanceId ?? DBNull.Value);
        var logs = await ReadLogsAsync(command, ct).ConfigureAwait(false);
        return logs.Count > 0 ? logs[0] : null;
    }

    #region Helpers

    private static string BuildWhereClause(SqliteCommand cmd, string? jobName, string? jobGroup, string? status, string? searchKeyword = null)
    {
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(jobName))
        {
            clauses.Add("job_name = @name");
            cmd.Parameters.AddWithValue("@name", jobName);
        }

        if (!string.IsNullOrWhiteSpace(jobGroup))
        {
            clauses.Add("job_group = @group");
            cmd.Parameters.AddWithValue("@group", jobGroup);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            clauses.Add("status = @status");
            cmd.Parameters.AddWithValue("@status", status);
        }

        if (!string.IsNullOrWhiteSpace(searchKeyword))
        {
            clauses.Add("(job_name LIKE @kw OR job_group LIKE @kw OR output LIKE @kw OR error LIKE @kw)");
            cmd.Parameters.AddWithValue("@kw", $"%{searchKeyword.Trim()}%");
        }

        return clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
    }

    private static async Task<IReadOnlyList<ExecutionLog>> ReadLogsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var logs = new List<ExecutionLog>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            logs.Add(new ExecutionLog
            {
                Id = reader.GetInt32(0),
                JobName = reader.GetString(1),
                JobGroup = reader.GetString(2),
                StartTime = DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc).ToLocalTime(),
                EndTime = reader.IsDBNull(4)
                    ? null
                    : DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc).ToLocalTime(),
                DurationMs = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                ExitCode = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                Status = Enum.Parse<ExecutionStatus>(reader.GetString(7)),
                Output = reader.IsDBNull(8) ? null : reader.GetString(8),
                Error = reader.IsDBNull(9) ? null : reader.GetString(9),
                Remark = reader.IsDBNull(10) ? null : reader.GetString(10),
                ExecutionRequestId = reader.IsDBNull(11) ? null : reader.GetString(11),
                TaskInstanceId = reader.IsDBNull(12) ? null : reader.GetString(12)
            });
        }

        return logs;
    }

    #endregion
}
