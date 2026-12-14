using Quartz;

using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

public partial class TaskSchedulerService
{
    private sealed record RandomReadContext(IReadOnlyDictionary<JobKey, RandomScheduleState> States,
        IReadOnlyDictionary<string, DateTimeOffset> NextTimes, IReadOnlyList<ScheduleConversion> Conversions);

    private async Task<RandomReadContext> ReadRandomContextAsync(CancellationToken ct)
    {
        var states = await randomRepository.GetAllAsync(ct).ConfigureAwait(false);
        return new(states.ToDictionary(s => new JobKey(s.Name, s.Group)),
            await randomRepository.GetNextTimesAsync(ct).ConfigureAwait(false),
            await randomRepository.GetConversionsAsync(ct).ConfigureAwait(false));
    }

    public async Task<string> CreateTaskAsync(TaskCreateRequest request, CancellationToken ct = default)
    {
        ValidateSchedule(request);
        string id;
        await using (var mutation = await mutationGate.EnterAsync(request.Name, request.Group, ct).ConfigureAwait(false))
        {
            await randomCoordinator.AssertNoConversionAsync(request.Name, request.Group, ct).ConfigureAwait(false);
            if (await scheduler.Exists(new JobKey(request.Name, request.Group), ct).ConfigureAwait(false) ||
                await randomRepository.GetAsync(request.Name, request.Group, ct).ConfigureAwait(false) != null)
                throw new ArgumentException("同名任务已存在或尚有未完成的创建/删除，请先恢复或删除。");
            if (request.TriggerType == TriggerType.Random)
            {
                await randomCoordinator.CreateLockedAsync(request, ct: ct).ConfigureAwait(false);
                id = $"{request.Group}.{request.Name}";
            }
            else id = await CreateTaskCoreAsync(request, ct).ConfigureAwait(false);
        }
        await NotifyTasksChangedAsync(request.Name, request.Group, ct).ConfigureAwait(false);
        return id;
    }

    private static void ValidateSchedule(TaskCreateRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Group);
        if (!Enum.IsDefined(request.TriggerType)) throw new ArgumentException("未知的调度类型。");
        if (request.TriggerType == TriggerType.Random)
            request.RandomSchedule = (request.RandomSchedule ?? throw new ArgumentException("缺少随机调度规则。")).Validate();
        if (request.TriggerType == TriggerType.Simple && (request.RepeatInterval <= TimeSpan.Zero || request.RepeatCount < -1))
            throw new ArgumentException("间隔必须为正数，重复次数必须大于等于 -1。");
        if (request.TriggerType == TriggerType.Cron && !CronExpression.TryParse(NormalizeCronExpression(request.CronExpression), out _))
            throw new ArgumentException("Cron 表达式无效。");
    }

    private async Task CheckExpectedAsync(IJobDetail job, TaskVersion? expected, CancellationToken ct)
    {
        if (expected == null) return;
        if (expected.TaskInstanceId != job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ||
            expected.ScheduleId != job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ScheduleKey))
            throw new InvalidOperationException("concurrent_update：目标任务身份已变化，请重新加载。");
        if (RandomScheduleCoordinator.IsRandom(job))
        {
            var state = await randomRepository.GetAsync(job.Key.Name, job.Key.Group, ct).ConfigureAwait(false);
            if (state != null) RandomScheduleCoordinator.CheckVersion(state, expected);
            else if (expected.ControlVersion != 0) throw new InvalidOperationException("concurrent_update：随机任务配置已撤销。");
        }
        else if (expected.ControlVersion != ReadRegularControlVersion(job))
            throw new InvalidOperationException("concurrent_update：任务配置已变化，请重新加载。");
    }

    private static long ReadRegularControlVersion(IJobDetail job) =>
        long.TryParse(job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ControlVersionKey), out var version) ? version : 0;

    private async Task<IJobDetail?> EnsureRegularTaskIdentityAsync(IJobDetail job, CancellationToken ct)
    {
        if (RandomScheduleCoordinator.IsRandom(job) && job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) != null)
            return job;
        if (!RandomScheduleCoordinator.IsRandom(job) &&
            job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) != null &&
            ReadRegularControlVersion(job) > 0)
            return job;

        await using var mutation = await mutationGate.EnterAsync(job.Key.Name, job.Key.Group, ct).ConfigureAwait(false);
        var current = await scheduler.GetJobDetail(job.Key, ct).ConfigureAwait(false);
        if (current == null || RandomScheduleCoordinator.IsRandom(current)) return current;
        if (current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) != null && ReadRegularControlVersion(current) > 0)
            return current;

        var data = CopyJobData(current);
        data[RandomScheduleCoordinator.InstanceKey] = current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? Guid.NewGuid().ToString("N");
        data[RandomScheduleCoordinator.ControlVersionKey] = RandomScheduleCoordinator.ControlVersionValue(Math.Max(1, ReadRegularControlVersion(current)));
        var migrated = JobBuilder.Create().OfType(current.JobType).WithIdentity(current.Key).WithDescription(current.Description)
            .UsingJobData(data).StoreDurably().Build();
        await scheduler.AddJob(migrated, AddJobOptions.Replacing, ct).ConfigureAwait(false);
        await NotifyTasksChangedAsync(job.Key.Name, job.Key.Group, ct).ConfigureAwait(false);
        return migrated;
    }

    private async Task AdvanceRegularTaskVersionAsync(string name, string group, CancellationToken ct)
    {
        var key = new JobKey(name, group);
        var current = await scheduler.GetJobDetail(key, ct).ConfigureAwait(false);
        if (current == null || RandomScheduleCoordinator.IsRandom(current)) return;
        var data = CopyJobData(current);
        data[RandomScheduleCoordinator.InstanceKey] = current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? Guid.NewGuid().ToString("N");
        data[RandomScheduleCoordinator.ControlVersionKey] = RandomScheduleCoordinator.ControlVersionValue(Math.Max(1, ReadRegularControlVersion(current)) + 1);
        var updated = JobBuilder.Create().OfType(current.JobType).WithIdentity(current.Key).WithDescription(current.Description)
            .UsingJobData(data).StoreDurably().Build();
        await scheduler.AddJob(updated, AddJobOptions.Replacing, ct).ConfigureAwait(false);
    }

    private static JobDataMap CopyJobData(IJobDetail job)
    {
        var data = new JobDataMap();
        foreach (var (key, value) in job.JobDataMap) data[key] = value;
        return data;
    }

    public async Task DeleteTaskAsync(string jobName, string jobGroup, TaskVersion? expectedVersion = null, CancellationToken ct = default)
    {
        await using (var mutation = await mutationGate.EnterAsync(jobName, jobGroup, ct).ConfigureAwait(false))
        {
            await randomCoordinator.AssertNoConversionAsync(jobName, jobGroup, ct).ConfigureAwait(false);
            var job = await scheduler.GetJobDetail(new JobKey(jobName, jobGroup), ct).ConfigureAwait(false);
            if (job != null) await CheckExpectedAsync(job, expectedVersion, ct).ConfigureAwait(false);
            var state = await randomRepository.GetAsync(jobName, jobGroup, ct).ConfigureAwait(false);
            if (state != null)
            {
                RandomScheduleCoordinator.CheckVersion(state, expectedVersion);
                var version = state.ControlVersion++; state.Lifecycle = "DeleteRequested";
                await randomRepository.SaveAsync(state, version, ct: ct).ConfigureAwait(false);
                await randomCoordinator.ReconcileLockedAsync(state, ct).ConfigureAwait(false);
            }
            else await DeleteTaskCoreAsync(jobName, jobGroup, ct).ConfigureAwait(false);
        }
        await NotifyTasksChangedAsync(jobName, jobGroup, ct).ConfigureAwait(false);
    }

    public async Task UpdateTaskAsync(string jobName, string jobGroup, TaskUpdateRequest request, CancellationToken ct = default)
    {
        await using (var mutation = await mutationGate.EnterAsync(jobName, jobGroup, ct).ConfigureAwait(false))
        {
            await randomCoordinator.AssertNoConversionAsync(jobName, jobGroup, ct).ConfigureAwait(false);
            var job = await scheduler.GetJobDetail(new JobKey(jobName, jobGroup), ct).ConfigureAwait(false)
                ?? throw new ArgumentException("任务不存在。");
            await CheckExpectedAsync(job, request.ExpectedVersion, ct).ConfigureAwait(false);
            if (request.Schedule != null)
            {
                request.Schedule.Name = jobName; request.Schedule.Group = jobGroup;
                ValidateSchedule(request.Schedule);
            }
            var changesRandomType = request.Schedule != null &&
                (RandomScheduleCoordinator.IsRandom(job) != (request.Schedule.TriggerType == TriggerType.Random));
            if (changesRandomType)
            {
                var target = request.Schedule!;
                target.JobData = job.JobDataMap.ToDictionary(p => p.Key, p => (object?)p.Value);
                if (request.JobData != null)
                    foreach (var (key, value) in request.JobData) target.JobData[key] = value;
                target.Description = request.Description ?? job.Description;
                await randomCoordinator.ConvertLockedAsync(target, job, ct).ConfigureAwait(false);
            }
            else
            {
                await UpdateTaskCoreAsync(jobName, jobGroup, request, ct).ConfigureAwait(false);
                if (request.Schedule != null)
                    await UpdateScheduleLockedAsync(jobName, jobGroup, request.Schedule, request.ExpectedVersion, ct).ConfigureAwait(false);
                else if (RandomScheduleCoordinator.IsRandom(job) && await randomRepository.GetAsync(jobName, jobGroup, ct).ConfigureAwait(false) is { } state)
                {
                    var version = state.ControlVersion++;
                    await randomRepository.SaveAsync(state, version, ct: ct).ConfigureAwait(false);
                }
                else if (!RandomScheduleCoordinator.IsRandom(job))
                    await AdvanceRegularTaskVersionAsync(jobName, jobGroup, ct).ConfigureAwait(false);
            }
        }
        await NotifyTasksChangedAsync(jobName, jobGroup, ct).ConfigureAwait(false);
    }

    private async Task UpdateScheduleLockedAsync(string name, string group, TaskCreateRequest definition, TaskVersion? expected, CancellationToken ct)
    {
        var job = await scheduler.GetJobDetail(new JobKey(name, group), ct).ConfigureAwait(false) ?? throw new ArgumentException("任务不存在。");
        definition.Name = name; definition.Group = group; definition.Description = job.Description;
        definition.JobData = job.JobDataMap.ToDictionary(k => k.Key, k => (object?)k.Value);
        definition.JobType = job.JobType.Type ?? typeof(Jobs.CommandJob);
        var wasRandom = RandomScheduleCoordinator.IsRandom(job);
        var existingRandom = wasRandom ? await randomRepository.GetAsync(name, group, ct).ConfigureAwait(false) : null;
        if (wasRandom && definition.TriggerType == TriggerType.Random && existingRandom != null)
        {
            await randomCoordinator.UpdateLockedAsync(existingRandom, definition.RandomSchedule!, expected, ct).ConfigureAwait(false);
        }
        else if (wasRandom || definition.TriggerType == TriggerType.Random)
            await randomCoordinator.ConvertLockedAsync(definition, job, ct).ConfigureAwait(false);
        else
        {
            await scheduler.AddJob(RandomScheduleCoordinator.BuildJob(definition,
                job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey), job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ScheduleKey)), AddJobOptions.Replacing, ct).ConfigureAwait(false);
            var triggerName = $"{name}_trigger";
            if (definition.TriggerType == TriggerType.Cron) await UpdateCronTriggerCoreAsync(triggerName, group, definition.CronExpression, ct).ConfigureAwait(false);
            else if (definition.TriggerType == TriggerType.OnStartup) await UpdateOnStartupTriggerCoreAsync(triggerName, group, ct).ConfigureAwait(false);
            else await UpdateSimpleTriggerCoreAsync(triggerName, group, definition.RepeatCount, definition.RepeatInterval, ct, definition.UseBootTime).ConfigureAwait(false);
        }
    }

    private async Task SetPausedAsync(string name, string group, bool paused, TaskVersion? expected, CancellationToken ct)
    {
        await using (var mutation = await mutationGate.EnterAsync(name, group, ct).ConfigureAwait(false))
        {
            await randomCoordinator.AssertNoConversionAsync(name, group, ct).ConfigureAwait(false);
            var job = await scheduler.GetJobDetail(new JobKey(name, group), ct).ConfigureAwait(false);
            if (job != null) await CheckExpectedAsync(job, expected, ct).ConfigureAwait(false);
            var state = await randomRepository.GetAsync(name, group, ct).ConfigureAwait(false);
            if (state != null)
            {
                RandomScheduleCoordinator.CheckVersion(state, expected);
                var version = state.ControlVersion++; state.IsPaused = paused;
                await randomRepository.SaveAsync(state, version, ct: ct).ConfigureAwait(false);
                await randomRepository.ExpireAsync(ct).ConfigureAwait(false);
                await randomCoordinator.ReconcileLockedAsync(state, ct).ConfigureAwait(false);
            }
            else
            {
                if (paused) await PauseTaskCoreAsync(name, group, ct).ConfigureAwait(false);
                else await ResumeTaskCoreAsync(name, group, ct).ConfigureAwait(false);
                await AdvanceRegularTaskVersionAsync(name, group, ct).ConfigureAwait(false);
            }
        }
        await NotifyTasksChangedAsync(name, group, ct).ConfigureAwait(false);
    }

    public Task PauseTaskAsync(string jobName, string jobGroup, TaskVersion? expectedVersion = null, CancellationToken ct = default) => SetPausedAsync(jobName, jobGroup, true, expectedVersion, ct);
    public Task ResumeTaskAsync(string jobName, string jobGroup, TaskVersion? expectedVersion = null, CancellationToken ct = default) => SetPausedAsync(jobName, jobGroup, false, expectedVersion, ct);

    public Task UpdateCronTriggerAsync(string triggerName, string triggerGroup, string cronExpression, CancellationToken ct = default) =>
        UpdateLegacyScheduleAsync(triggerName, triggerGroup, new TaskCreateRequest { TriggerType = TriggerType.Cron, CronExpression = cronExpression }, ct);
    public Task UpdateSimpleTriggerAsync(string triggerName, string triggerGroup, int repeatCount, TimeSpan interval, CancellationToken ct = default, bool useBootTime = false) =>
        UpdateLegacyScheduleAsync(triggerName, triggerGroup, new TaskCreateRequest { TriggerType = TriggerType.Simple, RepeatCount = repeatCount, RepeatInterval = interval, UseBootTime = useBootTime }, ct);
    public Task UpdateOnStartupTriggerAsync(string triggerName, string triggerGroup, CancellationToken ct = default) =>
        UpdateLegacyScheduleAsync(triggerName, triggerGroup, new TaskCreateRequest { TriggerType = TriggerType.OnStartup }, ct);

    private async Task UpdateLegacyScheduleAsync(string triggerName, string group, TaskCreateRequest definition, CancellationToken ct)
    {
        if (triggerName.StartsWith("random/", StringComparison.Ordinal)) throw new ArgumentException("合成随机触发项不能直接编辑，请使用任务级编辑入口。");
        var name = triggerName.EndsWith("_trigger", StringComparison.Ordinal) ? triggerName[..^8] : triggerName;
        definition.Name = name; definition.Group = group;
        ValidateSchedule(definition);
        await using (var mutation = await mutationGate.EnterAsync(name, group, ct).ConfigureAwait(false))
        {
            await randomCoordinator.AssertNoConversionAsync(name, group, ct).ConfigureAwait(false);
            await UpdateScheduleLockedAsync(name, group, definition, null, ct).ConfigureAwait(false);
            await AdvanceRegularTaskVersionAsync(name, group, ct).ConfigureAwait(false);
        }
        await NotifyTasksChangedAsync(name, group, ct).ConfigureAwait(false);
    }

    public async Task<ManualExecutionResult> TriggerJobAsync(string jobName, string jobGroup, TaskVersion? expectedVersion = null, CancellationToken ct = default)
    {
        var request = new ManualExecutionRequest { Name = jobName, Group = jobGroup, ExpectedVersion = expectedVersion };
        if (ipcSyncService != null) return await ipcSyncService.RequestManualExecutionAsync(request, ct).ConfigureAwait(false);
        return await manualExecution.SubmitAsync(request, ct).ConfigureAwait(false);
    }

    public Task<ManualExecutionResult> RequestManualExecutionAsync(ManualExecutionRequest request, CancellationToken ct = default) =>
        ipcSyncService != null ? ipcSyncService.RequestManualExecutionAsync(request, ct) : manualExecution.SubmitAsync(request, ct);
    public Task<ExecutionLog> ExecuteManualDirectAsync(ManualExecutionRequest request, CancellationToken ct = default) => manualExecution.ExecuteDirectAsync(request, ct);
    public Task DeleteTaskAsync(string jobName, string jobGroup, CancellationToken ct) => DeleteTaskAsync(jobName, jobGroup, null, ct);
    public Task PauseTaskAsync(string jobName, string jobGroup, CancellationToken ct) => PauseTaskAsync(jobName, jobGroup, null, ct);
    public Task ResumeTaskAsync(string jobName, string jobGroup, CancellationToken ct) => ResumeTaskAsync(jobName, jobGroup, null, ct);
    public Task<ManualExecutionResult> TriggerJobAsync(string jobName, string jobGroup, CancellationToken ct) => TriggerJobAsync(jobName, jobGroup, null, ct);

    public Task RecoverScheduleAsync(string operationId, bool abandon, CancellationToken ct = default) => randomCoordinator.RecoverConversionAsync(operationId, abandon, ct);

    private async Task SetPhysicalTriggerPausedAsync(string triggerName, string group, bool paused, CancellationToken ct)
    {
        if (triggerName.StartsWith("random/", StringComparison.Ordinal)) throw new ArgumentException("请使用任务级暂停/恢复，不能操作随机调度合成项。");
        var key = new TriggerKey(triggerName, group);
        var trigger = await scheduler.GetTrigger(key, ct).ConfigureAwait(false) ?? throw new ArgumentException("触发器不存在。");
        await using (var mutation = await mutationGate.EnterAsync(trigger.JobKey.Name, trigger.JobKey.Group, ct).ConfigureAwait(false))
        {
            var current = await scheduler.GetTrigger(key, ct).ConfigureAwait(false);
            if (current?.JobKey != trigger.JobKey) throw new InvalidOperationException("concurrent_update：触发器所属任务已改变。");
            if (paused) await scheduler.PauseTrigger(key, ct).ConfigureAwait(false);
            else await scheduler.ResumeTrigger(key, ct).ConfigureAwait(false);
            await AdvanceRegularTaskVersionAsync(trigger.JobKey.Name, trigger.JobKey.Group, ct).ConfigureAwait(false);
        }
        await NotifyTasksChangedAsync(trigger.JobKey.Name, trigger.JobKey.Group, ct).ConfigureAwait(false);
    }
}
