using System.Globalization;
using System.Text.Json;

using Microsoft.Data.Sqlite;

using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

/// <summary>随机配置、日期计划和执行机会的事务存储。</summary>
public sealed class RandomScheduleRepository(DatabaseProvider database, RandomScheduleGenerator generator, TimeProvider clock)
{
    private long _changeSequence;
    public long ChangeSequence => Interlocked.Read(ref _changeSequence);
    private static readonly JsonSerializerOptions Json = new();
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)!;

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string, object?)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private async Task<T> TransactionAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken ct)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var transaction = pooled.Connection.BeginTransaction(deferred: false);
        var result = await action(pooled.Connection, transaction).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (result is not false) Interlocked.Increment(ref _changeSequence);
        return result;
    }

    private static async Task<RandomScheduleState?> ReadStateAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        var state = Deserialize<RandomScheduleState>(reader.GetString(0));
        state.LastRandomStartUtc = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        return state;
    }

    public async Task<RandomScheduleState?> GetAsync(string name, string group, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null,
            "SELECT state_json,last_start_utc FROM random_schedules WHERE job_name=@n AND job_group=@g AND lifecycle<>'Retired' LIMIT 1", ("@n", name), ("@g", group));
        return await ReadStateAsync(command, ct).ConfigureAwait(false);
    }

    public async Task<RandomScheduleState?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "SELECT state_json,last_start_utc FROM random_schedules WHERE schedule_id=@id", ("@id", id));
        return await ReadStateAsync(command, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RandomScheduleState>> GetAllAsync(CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "SELECT state_json,last_start_utc FROM random_schedules WHERE lifecycle<>'Retired'");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<RandomScheduleState>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var state = Deserialize<RandomScheduleState>(reader.GetString(0));
            state.LastRandomStartUtc = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
            result.Add(state);
        }
        return result;
    }

    public Task SaveAsync(RandomScheduleState state, long? expectedVersion = null, DateOnly? cancelToday = null, bool cancelFuture = false, DateOnly? futureEffectiveDate = null, CancellationToken ct = default) =>
        TransactionAsync(async (connection, transaction) =>
        {
            using var command = expectedVersion == null
                ? Command(connection, transaction, "INSERT INTO random_schedules(schedule_id,task_instance_id,job_name,job_group,lifecycle,control_version,state_json) VALUES(@id,@instance,@n,@g,@l,@v,@json)",
                    ("@id", state.ScheduleId), ("@instance", state.TaskInstanceId), ("@n", state.Name), ("@g", state.Group), ("@l", state.Lifecycle), ("@v", state.ControlVersion), ("@json", Serialize(state)))
                : Command(connection, transaction, "UPDATE random_schedules SET lifecycle=@l,control_version=@v,state_json=@json WHERE schedule_id=@id AND control_version=@expected",
                    ("@id", state.ScheduleId), ("@l", state.Lifecycle), ("@v", state.ControlVersion), ("@expected", expectedVersion), ("@json", Serialize(state)));
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) throw new InvalidOperationException("concurrent_update：任务已被其他窗口或命令行修改。");
            if (cancelToday.HasValue || cancelFuture || state.Lifecycle is "DeleteRequested" or "Retired")
            {
                var date = cancelToday ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime);
                var predicate = state.Lifecycle is "DeleteRequested" or "Retired" ? "1=1" : cancelFuture
                    ? cancelToday.HasValue ? "(business_date>=@future OR business_date=@date)" : "business_date>=@future"
                    : "business_date=@date";
                using var cancel = Command(connection, transaction, $"""
                    UPDATE random_schedule_occurrences SET state='Cancelled',reason='规则或任务已撤销'
                    WHERE state='Pending' AND plan_id IN (SELECT plan_id FROM random_daily_plans WHERE schedule_id=@id AND {predicate});
                    UPDATE random_daily_plans SET is_current=0,outcome='Cancelled' WHERE schedule_id=@id AND {predicate};
                    """, ("@id", state.ScheduleId), ("@date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    ("@future", (futureEffectiveDate ?? date.AddDays(1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                await cancel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (cancelToday.HasValue && state.Lifecycle is not ("DeleteRequested" or "Retired"))
                {
                    using var fixedDay = Command(connection, transaction, "UPDATE random_daily_plans SET is_current=1 WHERE plan_id=(SELECT plan_id FROM random_daily_plans WHERE schedule_id=@id AND business_date=@date ORDER BY rowid DESC LIMIT 1)", ("@id", state.ScheduleId), ("@date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                    await fixedDay.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            return true;
        }, ct);

    public Task EnsureDayAsync(RandomScheduleState state, DateOnly date, DateTimeOffset now, TimeZoneInfo zone, CancellationToken ct = default) =>
        TransactionAsync(async (connection, transaction) =>
        {
            using var check = Command(connection, transaction, "SELECT control_version FROM random_schedules WHERE schedule_id=@id AND lifecycle IN ('Ready','Provisioning')", ("@id", state.ScheduleId));
            var version = await check.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (version == null || Convert.ToInt64(version) != state.ControlVersion) throw new InvalidOperationException("concurrent_update：随机计划生成期间规则已变化。");
            using var exists = Command(connection, transaction, "SELECT 1 FROM random_daily_plans WHERE schedule_id=@id AND business_date=@date AND is_current=1", ("@id", state.ScheduleId), ("@date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) != null) return false;
            var rule = state.PendingRule != null && state.EffectiveDate <= date ? state.PendingRule : state.ActiveRule;
            var sourceVersion = ReferenceEquals(rule, state.PendingRule) ? state.PendingSourceVersion!.Value : state.ActiveSourceVersion;
            var times = generator.Generate(rule, date, zone);
            var planId = Guid.NewGuid().ToString("N");
            var outcome = !rule.Includes(date) ? "NotSelected" : times.Count == 0 ? "Skipped" : "Generated";
            // 结束边界不在半开区间内，可能正好是夏令时不存在的本地时刻。
            var end = outcome == "Generated"
                ? new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(rule.StartTime), zone)).Add(rule.EndTime - rule.StartTime)
                : now;
            var canBackfillToday = date == DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime) &&
                rule.DailyCount == 1 && rule.BackfillMissedOnce;
            using var plan = Command(connection, transaction, "INSERT INTO random_daily_plans(plan_id,schedule_id,business_date,source_version,rule_json,is_current,outcome,reason) VALUES(@p,@s,@d,@v,@r,1,@o,@reason)",
                ("@p", planId), ("@s", state.ScheduleId), ("@d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("@v", sourceVersion), ("@r", Serialize(rule)), ("@o", outcome), ("@reason", outcome == "Skipped" ? "夏令时或偏移切换异常窗口" : null));
            await plan.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < times.Count; i++)
            {
                using var occurrence = Command(connection, transaction, "INSERT INTO random_schedule_occurrences(occurrence_id,plan_id,ordinal,scheduled_utc,window_end_utc,state,reason) VALUES(@id,@p,@i,@t,@e,@state,@reason)",
                    ("@id", Guid.NewGuid().ToString("N")), ("@p", planId), ("@i", i), ("@t", times[i].ToUnixTimeMilliseconds()), ("@e", end.ToUnixTimeMilliseconds()),
                    ("@state", times[i] < now && !canBackfillToday ? "Skipped" : "Pending"),
                    ("@reason", times[i] < now && !canBackfillToday ? "创建时计划时刻已过" : null));
                await occurrence.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            return true;
        }, ct);

    public async Task<IReadOnlyList<RandomOccurrence>> GetOccurrencesAsync(string scheduleId, DateOnly? date = null, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, """
            SELECT o.occurrence_id,o.plan_id,o.ordinal,o.scheduled_utc,o.window_end_utc,o.state,o.reason,o.claimed_utc,o.claim_token,p.business_date,p.schedule_id,p.rule_json
            FROM random_schedule_occurrences o JOIN random_daily_plans p ON o.plan_id=p.plan_id
            WHERE p.schedule_id=@id AND p.is_current=1 AND (@date IS NULL OR p.business_date=@date)
            AND (@date IS NOT NULL OR p.business_date>=@today) ORDER BY o.scheduled_utc
            """, ("@id", scheduleId), ("@date", date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("@today", DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<RandomOccurrence>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) result.Add(new RandomOccurrence
        {
            OccurrenceId = reader.GetString(0),
            PlanId = reader.GetString(1),
            Ordinal = reader.GetInt32(2),
            ScheduledUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
            WindowEndUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
            State = reader.GetString(5),
            Reason = reader.IsDBNull(6) ? null : reader.GetString(6),
            ClaimedUtc = reader.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
            ClaimToken = reader.IsDBNull(8) ? null : reader.GetString(8),
            BusinessDate = DateOnly.ParseExact(reader.GetString(9), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            ScheduleId = reader.GetString(10),
            BackfillAllowed = Deserialize<RandomScheduleOptions>(reader.GetString(11)).BackfillMissedOnce
        });
        return result;
    }

    public async Task<RandomDaySummary?> GetDayAsync(string scheduleId, DateOnly date, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "SELECT outcome,reason FROM random_daily_plans WHERE schedule_id=@s AND business_date=@d AND is_current=1",
            ("@s", scheduleId), ("@d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? new(date, reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : null;
    }

    public async Task<int> ExpireAsync(CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var command = Command(pooled.Connection, null, """
            UPDATE random_schedule_occurrences SET state='Skipped',reason='未触发或窗口已结束'
            WHERE state='Pending' AND (window_end_utc<=@now OR scheduled_utc+5000<@now)
              AND NOT EXISTS (
                   SELECT 1 FROM random_daily_plans p
                   WHERE p.plan_id=random_schedule_occurrences.plan_id
                     AND p.business_date=@today
                     AND json_extract(p.rule_json,'$.DailyCount')=1
                     AND json_extract(p.rule_json,'$.BackfillMissedOnce')=1)
            """, ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@today", today));
        var count = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (count > 0) Interlocked.Increment(ref _changeSequence);
        return count;
    }

    public async Task<int> RestoreMissedBackfillAsync(string scheduleId, DateOnly date, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, """
            UPDATE random_schedule_occurrences
            SET state='Pending',reason=NULL
            WHERE state='Skipped' AND reason IN ('创建时计划时刻已过','未触发或窗口已结束','超过晚到容忍或窗口结束')
              AND scheduled_utc<@now
              AND EXISTS (
                  SELECT 1 FROM random_daily_plans p
                  WHERE p.plan_id=random_schedule_occurrences.plan_id AND p.schedule_id=@schedule
                    AND p.business_date=@date AND p.is_current=1
                    AND json_extract(p.rule_json,'$.DailyCount')=1
                    AND json_extract(p.rule_json,'$.BackfillMissedOnce')=1)
            """, ("@now", now.ToUnixTimeMilliseconds()), ("@schedule", scheduleId),
            ("@date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        var count = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (count > 0) Interlocked.Increment(ref _changeSequence);
        return count;
    }

    public Task SkipForTimeZoneChangeAsync(string scheduleId, DateOnly today, CancellationToken ct = default) =>
        TransactionAsync(async (connection, transaction) =>
        {
            using var skip = Command(connection, transaction, """
                UPDATE random_schedule_occurrences SET state='Skipped',reason='SystemTimeZoneChanged'
                WHERE state='Pending' AND plan_id IN (SELECT plan_id FROM random_daily_plans WHERE schedule_id=@s);
                UPDATE random_daily_plans SET is_current=0 WHERE schedule_id=@s AND business_date>=@d;
                """, ("@s", scheduleId), ("@d", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            await skip.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            using var marker = Command(connection, transaction, "INSERT INTO random_daily_plans(plan_id,schedule_id,business_date,source_version,rule_json,is_current,outcome,reason) VALUES(@p,@s,@d,0,'{}',1,'Skipped','SystemTimeZoneChanged')",
                ("@p", Guid.NewGuid().ToString("N")), ("@s", scheduleId), ("@d", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            await marker.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task MarkDaySkippedAsync(RandomScheduleState state, DateOnly date, string reason, CancellationToken ct = default) =>
        TransactionAsync(async (connection, transaction) =>
        {
            using var deactivate = Command(connection, transaction,
                "UPDATE random_daily_plans SET is_current=0 WHERE schedule_id=@s AND business_date=@d AND is_current=1",
                ("@s", state.ScheduleId), ("@d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            await deactivate.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var rule = state.PendingRule != null && state.EffectiveDate <= date ? state.PendingRule : state.ActiveRule;
            var version = ReferenceEquals(rule, state.PendingRule) ? state.PendingSourceVersion!.Value : state.ActiveSourceVersion;
            using var marker = Command(connection, transaction,
                "INSERT INTO random_daily_plans(plan_id,schedule_id,business_date,source_version,rule_json,is_current,outcome,reason) VALUES(@p,@s,@d,@v,@r,1,'Skipped',@reason)",
                ("@p", Guid.NewGuid().ToString("N")), ("@s", state.ScheduleId),
                ("@d", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("@v", version),
                ("@r", Serialize(rule)), ("@reason", reason));
            await marker.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, ct);

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetNextTimesAsync(CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var command = Command(pooled.Connection, null, """
            SELECT p.schedule_id,MIN(CASE WHEN o.scheduled_utc<@now THEN @now ELSE o.scheduled_utc END) FROM random_daily_plans p
            JOIN random_schedule_occurrences o ON o.plan_id=p.plan_id JOIN random_schedules s ON s.schedule_id=p.schedule_id
            WHERE p.is_current=1 AND s.lifecycle='Ready' AND o.state='Pending'
              AND (o.window_end_utc>@now OR p.business_date=@today AND json_extract(p.rule_json,'$.DailyCount')=1 AND json_extract(p.rule_json,'$.BackfillMissedOnce')=1)
              AND (o.scheduled_utc+5000>=@now OR p.business_date=@today AND json_extract(p.rule_json,'$.DailyCount')=1 AND json_extract(p.rule_json,'$.BackfillMissedOnce')=1)
            GROUP BY p.schedule_id
            """, ("@now", now.ToUnixTimeMilliseconds()), ("@today", today));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new Dictionary<string, DateTimeOffset>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) result[reader.GetString(0)] = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        return result;
    }

    public Task<string?> ClaimAsync(string scheduleId, string occurrenceId, string instanceId, string owner, CancellationToken ct = default) =>
        TransactionAsync<string?>(async (connection, transaction) =>
        {
            using var query = Command(connection, transaction, """
                SELECT o.scheduled_utc,o.window_end_utc,o.state,p.rule_json,p.is_current,s.state_json,s.last_start_utc,p.business_date
                FROM random_schedule_occurrences o JOIN random_daily_plans p ON o.plan_id=p.plan_id JOIN random_schedules s ON s.schedule_id=p.schedule_id
                WHERE o.occurrence_id=@id AND s.schedule_id=@s AND s.task_instance_id=@instance
                """, ("@id", occurrenceId), ("@s", scheduleId), ("@instance", instanceId));
            long planned, end;
            RandomScheduleState state;
            RandomScheduleOptions rule;
            long? last;
            DateOnly businessDate;
            await using (var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.GetString(2) != "Pending" || reader.GetInt32(4) != 1) return null;
                planned = reader.GetInt64(0); end = reader.GetInt64(1);
                rule = Deserialize<RandomScheduleOptions>(reader.GetString(3)); state = Deserialize<RandomScheduleState>(reader.GetString(5));
                last = reader.IsDBNull(6) ? null : reader.GetInt64(6);
                businessDate = DateOnly.ParseExact(reader.GetString(7), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            if (state.IsPaused || state.Lifecycle != "Ready") return null;
            var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (now < planned) return null;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime);
            var backfillAllowed = rule.DailyCount == 1 && rule.BackfillMissedOnce && businessDate == today;
            var reason = (now > planned + 5000 || now >= end) && !backfillAllowed ? "超过晚到容忍或窗口结束" : last.HasValue && now - last < rule.MinimumInterval.TotalMilliseconds ? "实际启动间隔不足" : null;
            var token = reason == null ? Guid.NewGuid().ToString("N") : null;
            using var update = Command(connection, transaction, "UPDATE random_schedule_occurrences SET state=@state,reason=@reason,claim_token=@token,owner_session=@owner,claimed_utc=@now WHERE occurrence_id=@id AND state='Pending'",
                ("@state", reason == null ? "Claimed" : "Skipped"), ("@reason", reason), ("@token", token), ("@owner", owner), ("@now", now), ("@id", occurrenceId));
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (token != null)
            {
                using var start = Command(connection, transaction, "UPDATE random_schedules SET last_start_utc=@now WHERE schedule_id=@s", ("@now", now), ("@s", scheduleId));
                await start.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            return token;
        }, ct);

    public async Task FinishAsync(string occurrenceId, string token, bool success, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "UPDATE random_schedule_occurrences SET state=@s,finished_utc=@now WHERE occurrence_id=@id AND claim_token=@token AND state='Claimed'", ("@s", success ? "Completed" : "Failed"), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@id", occurrenceId), ("@token", token));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task RecoverClaimsAsync(string owner, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "UPDATE random_schedule_occurrences SET state='Unknown',reason='前一后台会话中断，外部结果未知' WHERE state='Claimed' AND owner_session<>@owner", ("@owner", owner));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task PruneAsync(CancellationToken ct = default) => TransactionAsync(async (connection, transaction) =>
    {
        using var cleanup = Command(connection, transaction, """
            DELETE FROM random_schedule_occurrences WHERE plan_id IN
                (SELECT p.plan_id FROM random_daily_plans p WHERE business_date<@cutoff
                 AND NOT EXISTS (SELECT 1 FROM random_schedule_occurrences o WHERE o.plan_id=p.plan_id AND o.state IN ('Pending','Claimed')));
            DELETE FROM random_daily_plans WHERE business_date<@cutoff
                AND NOT EXISTS (SELECT 1 FROM random_schedule_occurrences o WHERE o.plan_id=random_daily_plans.plan_id);
            """, ("@cutoff", DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime).AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        return await cleanup.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }, ct);

    public async Task SaveConversionAsync(ScheduleConversion operation, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "INSERT INTO random_schedule_operations(operation_id,job_name,job_group,stage,operation_json) VALUES(@id,@n,@g,@stage,@json) ON CONFLICT(operation_id) DO UPDATE SET stage=excluded.stage,operation_json=excluded.operation_json",
            ("@id", operation.OperationId), ("@n", operation.Name), ("@g", operation.Group), ("@stage", operation.Stage), ("@json", Serialize(operation)));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScheduleConversion>> GetConversionsAsync(CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "SELECT operation_json FROM random_schedule_operations WHERE stage NOT IN ('Completed','Abandoned')");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<ScheduleConversion>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) result.Add(Deserialize<ScheduleConversion>(reader.GetString(0)));
        return result;
    }

    public async Task<ScheduleConversion?> GetConversionAsync(string operationId, CancellationToken ct = default)
    {
        await using var pooled = await database.GetConnectionAsync(ct).ConfigureAwait(false);
        using var command = Command(pooled.Connection, null, "SELECT operation_json FROM random_schedule_operations WHERE operation_id=@id", ("@id", operationId));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json ? Deserialize<ScheduleConversion>(json) : null;
    }
}
