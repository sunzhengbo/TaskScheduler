using System.Diagnostics;

using Quartz;

using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

/// <summary>后台和本地人工运行共用的授权边界。</summary>
public sealed class ManualExecutionService(IScheduler scheduler, RandomScheduleRepository repository, RandomScheduleCoordinator coordinator,
    TaskMutationGate gate, ICommandExecutor executor, IExecutionLogService logs, TimeProvider clock)
{
    private async Task<IJobDetail> AuthorizeLockedAsync(ManualExecutionRequest request, CancellationToken ct)
    {
        if (request.ProtocolVersion != 1 || !Guid.TryParse(request.RequestId, out _)) throw new ArgumentException("不支持的人工执行协议或请求编号。");
        await coordinator.AssertNoConversionAsync(request.Name, request.Group, ct).ConfigureAwait(false);
        var job = await scheduler.GetJobDetail(new JobKey(request.Name, request.Group), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("任务不存在或已删除。");
        if (request.ExpectedVersion is { } expected &&
            (expected.TaskInstanceId != job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ||
             expected.ScheduleId != job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ScheduleKey)))
            throw new InvalidOperationException("concurrent_update：目标任务身份已变化。");
        if (request.ExpectedVersion is { } version && !RandomScheduleCoordinator.IsRandom(job) &&
            version.ControlVersion != ReadRegularControlVersion(job))
            throw new InvalidOperationException("concurrent_update：任务配置已变化，请重新加载。");
        if (RandomScheduleCoordinator.IsRandom(job))
        {
            var state = await repository.GetAsync(request.Name, request.Group, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("随机任务初始化尚未完成。");
            if (state.Lifecycle != "Ready") throw new InvalidOperationException("随机任务尚未就绪。");
            RandomScheduleCoordinator.CheckVersion(state, request.ExpectedVersion);
        }
        return job;
    }

    private static long ReadRegularControlVersion(IJobDetail job) =>
        long.TryParse(job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ControlVersionKey), out var version) ? version : 0;

    public async Task<ManualExecutionResult> SubmitAsync(ManualExecutionRequest request, CancellationToken ct = default)
    {
        try
        {
            await using var mutation = await gate.EnterAsync(request.Name, request.Group, ct).ConfigureAwait(false);
            var job = await AuthorizeLockedAsync(request, ct).ConfigureAwait(false);
            var currentVersion = request.ExpectedVersion?.ControlVersion ??
                (RandomScheduleCoordinator.IsRandom(job)
                    ? (await repository.GetAsync(request.Name, request.Group, ct).ConfigureAwait(false))?.ControlVersion ?? 0
                    : ReadRegularControlVersion(job));
            var data = new JobDataMap
            {
                [RandomScheduleCoordinator.SourceKey] = "Manual",
                [RandomScheduleCoordinator.RequestKey] = request.RequestId,
                [RandomScheduleCoordinator.InstanceKey] = job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? string.Empty,
                [RandomScheduleCoordinator.ScheduleKey] = job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ScheduleKey) ?? string.Empty,
                [RandomScheduleCoordinator.ControlVersionKey] = RandomScheduleCoordinator.ControlVersionValue(currentVersion)
            };
            await scheduler.TriggerJob(job.Key, data, ct).ConfigureAwait(false);
            return new(ManualExecutionStatus.Accepted, request.RequestId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new(ManualExecutionStatus.Rejected, request.RequestId, "execution_rejected", ex.Message);
        }
    }

    public async Task<ExecutionLog> ExecuteDirectAsync(ManualExecutionRequest request, CancellationToken ct = default)
    {
        CommandModel command;
        string? instance;
        await using (var mutation = await gate.EnterAsync(request.Name, request.Group, ct).ConfigureAwait(false))
        {
            var job = await AuthorizeLockedAsync(request, ct).ConfigureAwait(false);
            instance = job.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey);
            var json = job.JobDataMap.GetOptionalString("Command") ?? job.JobDataMap.GetOptionalString("Commands");
            command = CommandModel.DeserializeFromJson(json ?? "{}") ?? throw new ArgumentException("任务未配置有效命令。");
        }
        var log = new ExecutionLog
        {
            JobName = request.Name,
            JobGroup = request.Group,
            StartTime = clock.GetUtcNow().UtcDateTime,
            ExecutionRequestId = request.RequestId,
            TaskInstanceId = instance
        };
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await executor.ExecuteCommandAsync(command, ct: ct).ConfigureAwait(false);
            log.ExitCode = result.ExitCode; log.Output = result.Output; log.Error = result.Error;
            log.Status = result.ExitCode == 0 ? ExecutionStatus.Success : ExecutionStatus.Failed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { log.Status = ExecutionStatus.Cancelled; log.Error = "人工执行已取消"; }
        catch (Exception ex) { log.Status = ExecutionStatus.Failed; log.Error = ex.Message; }
        log.EndTime = clock.GetUtcNow().UtcDateTime; log.DurationMs = stopwatch.ElapsedMilliseconds;
        await logs.RecordExecutionAsync(log, CancellationToken.None).ConfigureAwait(false);
        return log;
    }
}
