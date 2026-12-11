using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using TaskScheduler.Cli.Formatting;
using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Cli.Commands.Task;

public sealed class TaskRunCommand(
    ITaskSchedulerService taskService,
    IExecutionLogService logService) : AsyncCommand<TaskRunCommand.Settings>
{
    public sealed class Settings : TaskTargetSettings
    {
        [CommandOption("--direct")]
        [Description("强制在当前 CLI 进程内直接同步执行任务命令并记录日志")]
        public bool Direct { get; set; }

        [CommandOption("--wait")]
        [Description("当交由后台调度器触发时，等待任务执行结束并打印输出结果")]
        public bool Wait { get; set; }

        [CommandOption("--timeout <SECONDS>")]
        [Description("等待后台调度器执行结果的最大超时秒数（默认 60 秒）")]
        [DefaultValue(60)]
        public int TimeoutSeconds { get; set; } = 60;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var task = await taskService.GetTaskAsync(settings.Name, settings.Group, cancellationToken);
        if (task == null)
        {
            CliOutputFormatter.PrintError($"未找到任务 '{settings.Group}.{settings.Name}'", settings.Json);
            return 1;
        }

        var request = new ManualExecutionRequest { Name = task.Name, Group = task.Group, ExpectedVersion = task.Version };
        if (settings.Direct || !SchedulerBootstrapService.IsBackgroundSchedulerRunning())
        {
            var direct = await taskService.ExecuteManualDirectAsync(request, cancellationToken);
            PrintExecutionResult(direct, settings.Json);
            return direct.Status == ExecutionStatus.Success ? 0 : 1;
        }

        var response = await taskService.RequestManualExecutionAsync(request, cancellationToken);
        if (response.Status == ManualExecutionStatus.NotSent)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var direct = await taskService.ExecuteManualDirectAsync(request, cancellationToken);
            PrintExecutionResult(direct, settings.Json);
            return direct.Status == ExecutionStatus.Success ? 0 : 1;
        }
        if (response.Status == ManualExecutionStatus.Rejected)
        {
            CliOutputFormatter.PrintError(response.Display, settings.Json);
            return 1;
        }
        if (!settings.Wait)
        {
            if (settings.Json) CliOutputFormatter.WriteJson(response);
            else AnsiConsole.MarkupLine(Markup.Escape($"{response.Display}，请求编号：{request.RequestId}"));
            return response.Status == ManualExecutionStatus.Accepted ? 0 : 1;
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)));
        try
        {
            while (true)
            {
                var log = await logService.GetByRequestAsync(request.RequestId, task.TaskInstanceId, wait.Token);
                if (log != null)
                {
                    PrintExecutionResult(log, settings.Json);
                    return log.Status == ExecutionStatus.Success ? 0 : 1;
                }
                await System.Threading.Tasks.Task.Delay(200, wait.Token);
            }
        }
        catch (OperationCanceledException)
        {
            CliOutputFormatter.PrintError($"本次执行结果尚未确认，请求编号：{request.RequestId}", settings.Json);
            return 1;
        }
    }

    private static void PrintExecutionResult(ExecutionLog log, bool isJson)
    {
        if (isJson)
        {
            CliOutputFormatter.WriteJson(new
            {
                log.JobName,
                log.JobGroup,
                log.Status,
                log.ExitCode,
                log.DurationMs,
                log.DurationDisplay,
                StartTime = log.StartTime.ToLocalTime(),
                EndTime = log.EndTime?.ToLocalTime(),
                log.Output,
                log.Error
            });
            return;
        }

        AnsiConsole.MarkupLine($"任务: [bold]{Markup.Escape(log.JobGroup)}.{Markup.Escape(log.JobName)}[/]");
        AnsiConsole.MarkupLine($"状态: {CliOutputFormatter.FormatExecutionStatusMarkup(log.Status)}  |  耗时: [cyan]{Markup.Escape(log.DurationDisplay)}[/]  |  退出码: [bold]{log.ExitCode?.ToString() ?? "—"}[/]");

        if (!string.IsNullOrEmpty(log.Output))
        {
            var outPanel = new Panel(Markup.Escape(log.Output.TrimEnd()))
                .Header("[bold green]标准输出 (stdout)[/]")
                .Border(BoxBorder.Rounded);
            AnsiConsole.Write(outPanel);
        }

        if (!string.IsNullOrEmpty(log.Error))
        {
            var errPanel = new Panel($"[red]{Markup.Escape(log.Error.TrimEnd())}[/]")
                .Header("[bold red]错误输出 (stderr)[/]")
                .Border(BoxBorder.Rounded);
            AnsiConsole.Write(errPanel);
        }
    }
}
