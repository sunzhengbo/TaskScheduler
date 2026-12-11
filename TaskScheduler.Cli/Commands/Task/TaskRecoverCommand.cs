using System.ComponentModel;

using Spectre.Console.Cli;

using TaskScheduler.Cli.Formatting;
using TaskScheduler.Cli.Infrastructure;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Cli.Commands.Task;

public sealed class TaskRecoverCommand(ITaskSchedulerService service) : AsyncCommand<TaskRecoverCommand.Settings>
{
    public sealed class Settings : GlobalCommandSettings
    {
        [CommandOption("--operation-id <ID>")]
        [Description("从任务详情获取的未完成转换编号")]
        public string OperationId { get; set; } = string.Empty;
        [CommandOption("--abandon")]
        [Description("放弃转换并保留安全停用状态")]
        public bool Abandon { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(settings.OperationId, out _)) { CliOutputFormatter.PrintError("必须指定有效 --operation-id", settings.Json); return 2; }
        await service.RecoverScheduleAsync(settings.OperationId, settings.Abandon, cancellationToken);
        CliOutputFormatter.PrintSuccess(settings.Abandon ? "转换已放弃" : "转换已恢复", settings.Json);
        return 0;
    }
}
