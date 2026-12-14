using System.Text.Json;
using System.Globalization;

using Microsoft.Extensions.Logging;
using Quartz;

using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

/// <summary>把随机业务状态投影为可恢复的 Quartz 单次触发器。</summary>
public sealed class RandomScheduleCoordinator(
    IScheduler scheduler,
    RandomScheduleRepository repository,
    TaskMutationGate gate,
    TimeProvider clock,
    ILogger<RandomScheduleCoordinator> logger)
{
    public const string InstanceKey = "TaskInstanceId";
    public const string ScheduleKey = "RandomScheduleId";
    public const string ControlVersionKey = "TaskControlVersion";
    public const string SourceKey = "ExecutionSource";
    public const string OccurrenceKey = "RandomOccurrenceId";
    public const string RequestKey = "ExecutionRequestId";
    public string OwnerSessionId { get; } = Guid.NewGuid().ToString("N");

    public static string ControlVersionValue(long version) => version.ToString(CultureInfo.InvariantCulture);

    public static bool IsRandom(IJobDetail job) => job.JobDataMap.GetOptionalString("ScheduleType") == nameof(TriggerType.Random);
    public static string TimeContext(TimeZoneInfo zone) => zone.ToSerializedString();
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.Local).DateTime);

    public static IJobDetail BuildJob(TaskCreateRequest request, string? instance = null, string? scheduleId = null)
    {
        var data = new JobDataMap();
        if (request.JobData != null)
            foreach (var (key, value) in request.JobData)
                if (value != null) data[key] = value is JsonElement json ? json.ToString() : value;
        data["RunOnStartup"] = (request.TriggerType == TriggerType.OnStartup).ToString();
        data["UseBootTime"] = request.UseBootTime.ToString();
        data["ScheduleType"] = request.TriggerType.ToString();
        if (instance != null) data[InstanceKey] = instance;
        else if (!data.ContainsKey(InstanceKey)) data[InstanceKey] = Guid.NewGuid().ToString("N");
        if (!data.ContainsKey(ControlVersionKey)) data[ControlVersionKey] = ControlVersionValue(1);
        if (scheduleId != null) data[ScheduleKey] = scheduleId;
        else if (request.TriggerType != TriggerType.Random) data.Remove(ScheduleKey);
        return JobBuilder.Create().OfType(request.JobType).WithIdentity(request.Name, request.Group)
            .WithDescription(request.Description).UsingJobData(data).StoreDurably().Build();
    }

    public async Task<RandomScheduleState> CreateLockedAsync(TaskCreateRequest request, string? instance = null, string? scheduleId = null, CancellationToken ct = default)
    {
        request.RandomSchedule = (request.RandomSchedule ?? throw new ArgumentException("随机调度必须提供执行星期、时间范围和次数。")).Validate();
        var state = new RandomScheduleState
        {
            Name = request.Name,
            Group = request.Group,
            ActiveRule = request.RandomSchedule,
            Bootstrap = request,
            TaskInstanceId = instance ?? Guid.NewGuid().ToString("N"),
            ScheduleId = scheduleId ?? Guid.NewGuid().ToString("N"),
            TimeContext = TimeContext(TimeZoneInfo.Local)
        };
        await repository.SaveAsync(state, ct: ct).ConfigureAwait(false);
        try { await ReconcileLockedAsync(state, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"schedule_saved：配置已保存（{state.ScheduleId}），投影待后台恢复。", ex);
        }
        return state;
    }

    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        await repository.ExpireAsync(ct).ConfigureAwait(false);
        await repository.PruneAsync(ct).ConfigureAwait(false);
        foreach (var operation in await repository.GetConversionsAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await using var mutation = await gate.EnterAsync(operation.Name, operation.Group, ct).ConfigureAwait(false);
                await RecoverConversionLockedAsync(operation, false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "恢复任务转换失败：{OperationId}", operation.OperationId); }
        }
        foreach (var candidate in await repository.GetAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await using var mutation = await gate.EnterAsync(candidate.Name, candidate.Group, ct).ConfigureAwait(false);
                var state = await repository.GetByIdAsync(candidate.ScheduleId, ct).ConfigureAwait(false);
                if (state != null) await ReconcileLockedAsync(state, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "协调随机调度失败：{Task}", candidate.Name); }
        }
    }

    public async Task ReconcileLockedAsync(RandomScheduleState state, CancellationToken ct = default)
    {
        var jobKey = new JobKey(state.Name, state.Group);
        var job = await scheduler.GetJobDetail(jobKey, ct).ConfigureAwait(false);
        if (state.Lifecycle == "DeleteRequested")
        {
            if (job != null && job.JobDataMap.GetOptionalString(InstanceKey) == state.TaskInstanceId)
                await scheduler.DeleteJob(jobKey, ct).ConfigureAwait(false);
            var oldVersion = state.ControlVersion++;
            state.Lifecycle = "Retired";
            await repository.SaveAsync(state, oldVersion, ct: ct).ConfigureAwait(false);
            return;
        }
        if (state.Lifecycle == "Retired") return;
        if (job == null && state.Lifecycle == "Provisioning" && state.Bootstrap != null)
        {
            job = BuildJob(state.Bootstrap, state.TaskInstanceId, state.ScheduleId);
            await scheduler.AddJob(job, new AddJobOptions(), ct).ConfigureAwait(false);
        }
        if (job == null || job.JobDataMap.GetOptionalString(InstanceKey) != state.TaskInstanceId ||
            job.JobDataMap.GetOptionalString(ScheduleKey) != state.ScheduleId || !IsRandom(job)) return;
        var today = Today;
        var zone = TimeZoneInfo.Local;
        var context = TimeContext(zone);
        if (state.TimeContext != context)
        {
            await repository.SkipForTimeZoneChangeAsync(state.ScheduleId, today, ct).ConfigureAwait(false);
            var oldVersion = state.ControlVersion++;
            state.TimeContext = context;
            await repository.SaveAsync(state, oldVersion, ct: ct).ConfigureAwait(false);
        }
        if (state.PendingRule != null && state.EffectiveDate <= today)
        {
            var oldVersion = state.ControlVersion++;
            state.ActiveRule = state.PendingRule;
            state.ActiveSourceVersion = state.PendingSourceVersion!.Value;
            state.PendingRule = null; state.PendingSourceVersion = null; state.EffectiveDate = null;
            await repository.SaveAsync(state, oldVersion, ct: ct).ConfigureAwait(false);
        }
        var now = clock.GetUtcNow();
        await repository.EnsureDayAsync(state, today, now, zone, ct).ConfigureAwait(false);
        await repository.RestoreMissedBackfillAsync(state.ScheduleId, today, now, ct).ConfigureAwait(false);
        var next = Enumerable.Range(1, 7).Select(today.AddDays).First(date =>
            (state.PendingRule != null && state.EffectiveDate <= date ? state.PendingRule : state.ActiveRule).Includes(date));
        await repository.EnsureDayAsync(state, next, now, zone, ct).ConfigureAwait(false);
        if (state.Lifecycle == "Provisioning")
        {
            var oldVersion = state.ControlVersion++;
            state.Lifecycle = "Ready"; state.Bootstrap = null;
            await repository.SaveAsync(state, oldVersion, ct: ct).ConfigureAwait(false);
        }
        var occurrences = await repository.GetOccurrencesAsync(state.ScheduleId, ct: ct).ConfigureAwait(false);
        var desired = occurrences.Where(o => !state.IsPaused && o.State == "Pending" &&
                (o.ScheduledUtc.AddSeconds(5) >= now || o.BackfillAllowed && o.BusinessDate == today) &&
                (o.WindowEndUtc > now || o.BackfillAllowed && o.BusinessDate == today))
            .ToDictionary(o => TriggerKeyFor(o));
        foreach (var trigger in await scheduler.GetTriggersOfJob(jobKey, ct).ConfigureAwait(false))
            if (trigger.JobDataMap.GetOptionalString(ScheduleKey) == state.ScheduleId && !desired.ContainsKey(trigger.Key))
                await scheduler.UnscheduleJob(trigger.Key, ct).ConfigureAwait(false);
        foreach (var (key, occurrence) in desired)
        {
            if (await scheduler.Exists(key, ct).ConfigureAwait(false)) continue;
            var trigger = TriggerBuilder.Create().WithIdentity(key).ForJob(jobKey)
                .StartAt(occurrence.ScheduledUtc < now ? now : occurrence.ScheduledUtc)
                .WithSimpleSchedule(s => s.WithRepeatCount(0).WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount))
                .UsingJobData(SourceKey, "Random").UsingJobData(InstanceKey, state.TaskInstanceId)
                .UsingJobData(ScheduleKey, state.ScheduleId).UsingJobData(OccurrenceKey, occurrence.OccurrenceId).Build();
            await scheduler.ScheduleJob(trigger, new ScheduleJobOptions(), ct).ConfigureAwait(false);
        }
    }

    public static TriggerKey TriggerKeyFor(RandomOccurrence occurrence) => new($"random/{occurrence.ScheduleId}/{occurrence.PlanId}/{occurrence.Ordinal}", "RANDOM");

    public async Task UpdateLockedAsync(RandomScheduleState state, RandomScheduleOptions options, TaskVersion? expected, CancellationToken ct)
    {
        CheckVersion(state, expected);
        options = options.Validate();
        if (RandomScheduleRepository.Serialize(options) == RandomScheduleRepository.Serialize(state.PendingRule ?? state.ActiveRule))
        {
            var version = state.ControlVersion++;
            await repository.SaveAsync(state, version, ct: ct).ConfigureAwait(false);
            return;
        }
        await repository.EnsureDayAsync(state, Today, clock.GetUtcNow(), TimeZoneInfo.Local, ct).ConfigureAwait(false);
        var oldVersion = state.ControlVersion++;
        state.PendingRule = options; state.PendingSourceVersion = state.ControlVersion; state.EffectiveDate = options.NextDate(Today);
        await repository.SaveAsync(state, oldVersion, !options.Includes(Today) ? Today : null, true, state.EffectiveDate, ct).ConfigureAwait(false);
        await ReconcileLockedAsync(state, ct).ConfigureAwait(false);
    }

    public static void CheckVersion(RandomScheduleState state, TaskVersion? expected)
    {
        if (expected != null && expected != state.Version)
            throw new InvalidOperationException("concurrent_update：任务已被其他窗口或命令行修改，请重新加载。");
    }

    public async Task AssertNoConversionAsync(string name, string group, CancellationToken ct)
    {
        if ((await repository.GetConversionsAsync(ct).ConfigureAwait(false)).Any(o => o.Name == name && o.Group == group))
            throw new InvalidOperationException("conversion_pending：请先重试或放弃未完成的转换。");
    }

    public async Task ConvertLockedAsync(TaskCreateRequest target, IJobDetail source, CancellationToken ct)
    {
        await AssertNoConversionAsync(target.Name, target.Group, ct).ConfigureAwait(false);
        var operation = new ScheduleConversion
        {
            Name = target.Name,
            Group = target.Group,
            TaskInstanceId = source.JobDataMap.GetOptionalString(InstanceKey) ?? Guid.NewGuid().ToString("N"),
            SourceScheduleId = IsRandom(source) ? source.JobDataMap.GetOptionalString(ScheduleKey) : null,
            TargetScheduleId = target.TriggerType == TriggerType.Random ? Guid.NewGuid().ToString("N") : null,
            Target = target
        };
        var sourceTriggers = await scheduler.GetTriggersOfJob(source.Key, ct).ConfigureAwait(false);
        var sourceTrigger = sourceTriggers.FirstOrDefault(t => t.Key.Name == $"{source.Key.Name}_trigger");
        var sourceState = operation.SourceScheduleId == null ? null : await repository.GetByIdAsync(operation.SourceScheduleId, ct).ConfigureAwait(false);
        operation.Source = new TaskCreateRequest
        {
            Name = source.Key.Name,
            Group = source.Key.Group,
            Description = source.Description,
            JobData = source.JobDataMap.ToDictionary(p => p.Key, p => (object?)p.Value),
            TriggerType = IsRandom(source) ? TriggerType.Random : bool.TryParse(source.JobDataMap.GetOptionalString("RunOnStartup"), out var startup) && startup ? TriggerType.OnStartup : sourceTrigger is ICronTrigger ? TriggerType.Cron : TriggerType.Simple,
            CronExpression = (sourceTrigger as ICronTrigger)?.CronExpressionString ?? string.Empty,
            RepeatCount = (sourceTrigger as ISimpleTrigger)?.RepeatCount ?? -1,
            RepeatInterval = (sourceTrigger as ISimpleTrigger)?.RepeatInterval ?? TimeSpan.FromMinutes(30),
            UseBootTime = bool.TryParse(source.JobDataMap.GetOptionalString("UseBootTime"), out var useBootTime) && useBootTime,
            RandomSchedule = sourceState?.ActiveRule
        };
        // 在意图持久化前固定源身份，恢复时才能区分同名新任务。
        source.JobDataMap[InstanceKey] = operation.TaskInstanceId;
        await scheduler.AddJob(source, AddJobOptions.Replacing, ct).ConfigureAwait(false);
        await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
        await RecoverConversionLockedAsync(operation, false, ct).ConfigureAwait(false);
    }

    public async Task RecoverConversionAsync(string operationId, bool abandon, CancellationToken ct = default)
    {
        var operation = (await repository.GetConversionsAsync(ct).ConfigureAwait(false)).FirstOrDefault(o => o.OperationId == operationId)
            ?? await repository.GetConversionAsync(operationId, ct).ConfigureAwait(false)
            ?? throw new ArgumentException("未找到转换操作。");
        await using var mutation = await gate.EnterAsync(operation.Name, operation.Group, ct).ConfigureAwait(false);
        await RecoverConversionLockedAsync(operation, abandon, ct).ConfigureAwait(false);
    }

    private async Task RecoverConversionLockedAsync(ScheduleConversion operation, bool abandon, CancellationToken ct)
    {
        operation = await repository.GetConversionAsync(operation.OperationId, ct).ConfigureAwait(false)
            ?? throw new ArgumentException("转换操作不存在。");
        if (operation.Stage is "Completed" or "Abandoned") return;
        try
        {
            var key = new JobKey(operation.Name, operation.Group);
            var current = await scheduler.GetJobDetail(key, ct).ConfigureAwait(false);
            if (current != null && current.JobDataMap.GetOptionalString(InstanceKey) != operation.TaskInstanceId)
                throw new InvalidOperationException("concurrent_update：转换目标已由同名新任务占用。");
            if (operation.Stage == "SourceRevoked" && current?.JobDataMap.GetOptionalString("ScheduleType") == operation.Target.TriggerType.ToString())
            {
                var targetReady = operation.Target.TriggerType == TriggerType.Random
                    ? operation.TargetScheduleId != null && (await repository.GetByIdAsync(operation.TargetScheduleId, ct).ConfigureAwait(false))?.Lifecycle == "Ready"
                    : operation.Target.TriggerType == TriggerType.OnStartup || await scheduler.Exists(new TriggerKey($"{operation.Name}_trigger", operation.Group), ct).ConfigureAwait(false);
                if (targetReady)
                {
                    operation.Stage = "TargetApplied";
                    await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
                }
            }
            if (abandon && operation.Stage == "Prepared")
            {
                operation.Stage = "Abandoned";
                await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
                return;
            }
            if (abandon && operation.Stage == "SourceRevoked")
            {
                // 放弃撤销后的转换只能保留停用源，不能先执行用户已经放弃的目标。
                foreach (var trigger in await scheduler.GetTriggersOfJob(key, ct).ConfigureAwait(false))
                    await scheduler.UnscheduleJob(trigger.Key, ct).ConfigureAwait(false);
                if (operation.TargetScheduleId != null && await repository.GetByIdAsync(operation.TargetScheduleId, ct).ConfigureAwait(false) is { } partial)
                {
                    var version = partial.ControlVersion++; partial.Lifecycle = "Retired";
                    await repository.SaveAsync(partial, version, ct: ct).ConfigureAwait(false);
                }
                if (operation.Source is { } sourceDefinition)
                {
                    if (sourceDefinition.TriggerType == TriggerType.Random)
                    {
                        if (operation.SourceScheduleId == null ||
                            await repository.GetByIdAsync(operation.SourceScheduleId, ct).ConfigureAwait(false) is not { } sourceState ||
                            sourceState.TaskInstanceId != operation.TaskInstanceId)
                            throw new InvalidOperationException("原随机调度状态不存在或身份已变化，无法安全放弃转换。");
                        var sourceVersion = sourceState.ControlVersion++;
                        sourceState.Lifecycle = "Ready";
                        sourceState.IsPaused = true;
                        sourceState.Bootstrap = null;
                        await repository.SaveAsync(sourceState, sourceVersion, ct: ct).ConfigureAwait(false);
                        await repository.MarkDaySkippedAsync(sourceState, Today, "转换已放弃，今日计划不自动重抽", ct).ConfigureAwait(false);
                    }
                    var disabled = BuildJob(sourceDefinition, operation.TaskInstanceId, operation.SourceScheduleId);
                    disabled.JobDataMap["IsPaused"] = "true";
                    disabled.JobDataMap["NeedsConfiguration"] = "true";
                    await scheduler.AddJob(disabled, AddJobOptions.Replacing, ct).ConfigureAwait(false);
                }
                operation.Stage = "Abandoned";
                await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
                return;
            }
            if (operation.Stage == "Prepared")
            {
                if (operation.SourceScheduleId != null && await repository.GetByIdAsync(operation.SourceScheduleId, ct).ConfigureAwait(false) is { } source)
                {
                    var oldVersion = source.ControlVersion++;
                    source.Lifecycle = "Retired";
                    await repository.SaveAsync(source, oldVersion, ct: ct).ConfigureAwait(false);
                }
                foreach (var trigger in await scheduler.GetTriggersOfJob(key, ct).ConfigureAwait(false))
                    await scheduler.UnscheduleJob(trigger.Key, ct).ConfigureAwait(false);
                operation.Stage = "SourceRevoked";
                await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
            }
            if (operation.Stage == "SourceRevoked")
            {
                var target = operation.Target;
                if (target.TriggerType == TriggerType.Random)
                {
                    var state = await repository.GetByIdAsync(operation.TargetScheduleId!, ct).ConfigureAwait(false);
                    if (state == null)
                    {
                        // 目标身份在意图中已固定，重复恢复不能分配新轮次。
                        await scheduler.AddJob(BuildJob(target, operation.TaskInstanceId, operation.TargetScheduleId), AddJobOptions.Replacing, ct).ConfigureAwait(false);
                        state = await CreateLockedAsync(target, operation.TaskInstanceId, operation.TargetScheduleId, ct).ConfigureAwait(false);
                    }
                    else await ReconcileLockedAsync(state, ct).ConfigureAwait(false);
                }
                else await ApplyRegularLockedAsync(target, operation.TaskInstanceId, ct).ConfigureAwait(false);
                operation.Stage = "TargetApplied";
                await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
            }
            if (abandon)
            {
                var state = operation.TargetScheduleId == null ? null : await repository.GetByIdAsync(operation.TargetScheduleId, ct).ConfigureAwait(false);
                if (state != null)
                {
                    var version = state.ControlVersion++; state.IsPaused = true;
                    await repository.SaveAsync(state, version, ct: ct).ConfigureAwait(false);
                    await ReconcileLockedAsync(state, ct).ConfigureAwait(false);
                }
                else
                {
                    var targetJob = await scheduler.GetJobDetail(key, ct).ConfigureAwait(false);
                    if (targetJob != null && operation.Target.TriggerType == TriggerType.OnStartup)
                    {
                        targetJob.JobDataMap["IsPaused"] = "true";
                        await scheduler.AddJob(targetJob, AddJobOptions.Replacing, ct).ConfigureAwait(false);
                    }
                    await scheduler.PauseJob(key, ct).ConfigureAwait(false);
                }
            }
            operation.Stage = abandon ? "Abandoned" : "Completed"; operation.LastError = null;
            await repository.SaveConversionAsync(operation, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            operation.LastError = ex is OperationCanceledException ? "操作已取消，可重试恢复" : "转换尚未完成，请重试或放弃";
            await repository.SaveConversionAsync(operation, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task ApplyRegularLockedAsync(TaskCreateRequest request, string? instance, CancellationToken ct)
    {
        var job = BuildJob(request, instance);
        await scheduler.AddJob(job, AddJobOptions.Replacing, ct).ConfigureAwait(false);
        var key = new TriggerKey($"{request.Name}_trigger", request.Group);
        await scheduler.UnscheduleJob(key, ct).ConfigureAwait(false);
        if (request.TriggerType == TriggerType.OnStartup) return;
        var builder = TriggerBuilder.Create().WithIdentity(key).ForJob(job.Key);
        var trigger = request.TriggerType switch
        {
            TriggerType.Cron => builder.WithCronSchedule(TaskSchedulerService.NormalizeCronExpression(request.CronExpression), s => s.InTimeZone(TimeZoneInfo.Local).WithMisfireInstruction(CronTriggerMisfireInstruction.FireAndProceed)).Build(),
            TriggerType.Simple => builder.StartAt(TaskSchedulerService.CalculateStartTime(request.UseBootTime, request.RepeatInterval))
                .WithSimpleSchedule(s => s.WithInterval(request.RepeatInterval).WithRepeatCount(request.RepeatCount).WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount)).Build(),
            _ => throw new ArgumentException("未知的调度类型。")
        };
        await scheduler.ScheduleJob(trigger, new ScheduleJobOptions(), ct).ConfigureAwait(false);
    }
}
