using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Quartz;
using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Core.Jobs;

[DisallowConcurrentExecution]
public class CommandJob(
    ICommandExecutor commandExecutor,
    IExecutionLogService executionLogService,
    ILogger<CommandJob> logger,
    RandomScheduleRepository repository,
    RandomScheduleCoordinator coordinator,
    TimeProvider clock) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var data = context.Trigger.JobDataMap;
        var source = data.GetOptionalString(RandomScheduleCoordinator.SourceKey);
        string? token = null;
        var occurrence = data.GetOptionalString(RandomScheduleCoordinator.OccurrenceKey);
        if (source == "Random")
        {
            token = await repository.ClaimAsync(data.GetOptionalString(RandomScheduleCoordinator.ScheduleKey) ?? string.Empty,
                occurrence ?? string.Empty, data.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? string.Empty,
                coordinator.OwnerSessionId, cancellationToken).ConfigureAwait(false);
            if (token == null) return;
        }
        else if (source == "Manual")
        {
            var current = await context.Scheduler.GetJobDetail(context.JobDetail.Key, cancellationToken).ConfigureAwait(false);
            var requestedVersion = long.TryParse(data.GetOptionalString(RandomScheduleCoordinator.ControlVersionKey), out var version) ? version : -1;
            var currentVersion = current == null ? -1 : RandomScheduleCoordinator.IsRandom(current)
                ? (await repository.GetAsync(context.JobDetail.Key.Name, context.JobDetail.Key.Group, cancellationToken).ConfigureAwait(false))?.ControlVersion ?? -1
                : long.TryParse(current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ControlVersionKey), out var jobVersion) ? jobVersion : -1;
            if (current == null || requestedVersion < 0 || currentVersion != requestedVersion ||
                !Guid.TryParse(data.GetOptionalString(RandomScheduleCoordinator.RequestKey), out _) ||
                (current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? string.Empty) != (data.GetOptionalString(RandomScheduleCoordinator.InstanceKey) ?? string.Empty) ||
                (current.JobDataMap.GetOptionalString(RandomScheduleCoordinator.ScheduleKey) ?? string.Empty) != (data.GetOptionalString(RandomScheduleCoordinator.ScheduleKey) ?? string.Empty) ||
                (await repository.GetConversionsAsync(cancellationToken).ConfigureAwait(false)).Any(o => o.Name == context.JobDetail.Key.Name && o.Group == context.JobDetail.Key.Group))
            {
                await RecordLogAsync(context, context.JobDetail.Key.Name, context.JobDetail.Key.Group, clock.GetUtcNow().UtcDateTime,
                    0, null, ExecutionStatus.Failed, null, "人工请求目标身份已变化或转换尚未完成").ConfigureAwait(false);
                return;
            }
        }
        else if (RandomScheduleCoordinator.IsRandom(context.JobDetail)) return;
        var success = false;
        try { success = await ExecuteCommandAsync(context, cancellationToken).ConfigureAwait(false); }
        finally
        {
            if (token != null) await repository.FinishAsync(occurrence!, token, success, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<bool> ExecuteCommandAsync(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var jobData = context.JobDetail.JobDataMap;
        string? commandJson = null;
        if (jobData.TryGetValue("Command", out var commandVal))
            commandJson = commandVal?.ToString();
        else if (jobData.TryGetValue("Commands", out var commandsVal))
            commandJson = commandsVal?.ToString();

        var jobName = context.JobDetail.Key.Name;
        var jobGroup = context.JobDetail.Key.Group;
        var startTime = clock.GetUtcNow().UtcDateTime;

        if (string.IsNullOrEmpty(commandJson))
        {
            logger.LogWarning("作业 '{JobKey}' 未配置命令数据 (Command)，跳过执行", context.JobDetail.Key);
            await RecordLogAsync(context, jobName, jobGroup, startTime, 0, null, ExecutionStatus.Failed, null, "未配置命令数据 (Command)").ConfigureAwait(false);
            return false;
        }

        var command = CommandModel.DeserializeFromJson(commandJson);
        if (command == null)
        {
            logger.LogWarning("作业 '{JobKey}' 命令数据格式非法，反序列化失败: {Json}", context.JobDetail.Key, commandJson);
            await RecordLogAsync(context, jobName, jobGroup, startTime, 0, null, ExecutionStatus.Failed, null, $"命令数据格式非法，反序列化失败: {commandJson}").ConfigureAwait(false);
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        var overallStatus = ExecutionStatus.Success;
        int? lastExitCode = null;
        string? output = null;
        string? error;

        try
        {
            var result = await commandExecutor.ExecuteCommandAsync(
                command,
                cancellationToken).ConfigureAwait(false);
            lastExitCode = result.ExitCode;
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("命令 '{CommandName}' 执行完成 (退出码: {ExitCode})", command.Name, result.ExitCode);

            output = result.Output;
            error = result.Error;

            if (!string.IsNullOrEmpty(result.Output))
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("命令输出: {Output}", result.Output);
            }

            if (result.ExitCode != 0)
            {
                overallStatus = ExecutionStatus.Failed;
                error = string.IsNullOrEmpty(result.Error)
                    ? $"退出码: {result.ExitCode}"
                    : $"{result.Error}\n退出码: {result.ExitCode}";
            }
        }
        catch (Exception ex)
        {
            overallStatus = ExecutionStatus.Failed;
            error = ex.Message;
            logger.LogError(ex, "命令 '{CommandName}' 执行失败", command.Name);
        }

        stopwatch.Stop();

        await RecordLogAsync(
            context, jobName,
            jobGroup,
            startTime,
            stopwatch.ElapsedMilliseconds,
            lastExitCode,
            overallStatus,
            output,
            error).ConfigureAwait(false);
        return overallStatus == ExecutionStatus.Success;
    }

    private async Task RecordLogAsync(
        IJobExecutionContext context,
        string jobName,
        string jobGroup,
        DateTime startTime,
        long durationMs,
        int? exitCode,
        ExecutionStatus status,
        string? output,
        string? error)
    {
        try
        {
            var log = new ExecutionLog
            {
                JobName = jobName,
                JobGroup = jobGroup,
                StartTime = startTime,
                EndTime = clock.GetUtcNow().UtcDateTime,
                ExecutionRequestId = context.Trigger.JobDataMap.GetOptionalString(RandomScheduleCoordinator.RequestKey),
                TaskInstanceId = context.JobDetail.JobDataMap.GetOptionalString(RandomScheduleCoordinator.InstanceKey),
                DurationMs = durationMs,
                ExitCode = exitCode,
                Status = status,
                Output = !string.IsNullOrEmpty(output) ? output : null,
                Error = !string.IsNullOrEmpty(error) ? error : null
            };
            await executionLogService.RecordExecutionAsync(log).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "记录执行日志失败");
        }
    }
}
