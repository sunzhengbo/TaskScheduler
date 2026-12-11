using System.ComponentModel;
using System.Text.Json;
using Spectre.Console.Cli;
using TaskScheduler.Cli.Formatting;
using TaskScheduler.Cli.Infrastructure;
using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Cli.Commands.Task;

public sealed class TaskUpdateCommand(
    ITaskSchedulerService taskService,
    IToolConfigService toolService) : AsyncCommand<TaskUpdateCommand.Settings>
{
    public sealed class Settings : GlobalCommandSettings
    {
        [CommandOption("--days <DAYS>")]
        [Description("执行星期，周一至周日为 1～7，例如 1,2,3,4,5")]
        public string? Days { get; set; }
        [CommandOption("--window-start <HH:mm>")]
        public string? WindowStart { get; set; }
        [CommandOption("--window-end <HH:mm>")]
        public string? WindowEnd { get; set; }
        [CommandOption("--daily-count <COUNT>")]
        public int? DailyCount { get; set; }
        [CommandOption("--min-interval <HH:mm:ss>")]
        public string? MinInterval { get; set; }
        [CommandOption("--backfill-missed-once <ENABLED>")]
        [Description("每日执行一次时，错过计划后是否在当天补签（true/false）")]
        public bool? BackfillMissedOnce { get; set; }
        internal bool HasRandomOptions => Days != null || WindowStart != null || WindowEnd != null || DailyCount.HasValue || MinInterval != null || BackfillMissedOnce.HasValue;
        internal RandomScheduleOptions ResolveRandomOptions(RandomScheduleOptions? existing = null) =>
            RandomScheduleOptions.Parse(Days, WindowStart, WindowEnd, DailyCount, MinInterval, existing, BackfillMissedOnce);

        [CommandArgument(0, "<NAME>")]
        [Description("要更新的任务名称")]
        public string Name { get; set; } = string.Empty;

        [CommandOption("-g|--group <GROUP>")]
        [Description("任务所属分组（默认 DEFAULT）")]
        [DefaultValue("DEFAULT")]
        public string Group { get; set; } = "DEFAULT";

        [CommandOption("-d|--description <DESC>")]
        [Description("更新任务描述")]
        public string? Description { get; set; }

        [CommandOption("-p|--priority <PRIORITY>")]
        [Description("更新任务优先级（Low, Normal, High）")]
        public TaskPriority? Priority { get; set; }

        [CommandOption("-t|--trigger-type <TYPE>")]
        [Description("更新触发器类型（Cron, Simple, OnStartup, Random）")]
        public TriggerType? TriggerType { get; set; }

        [CommandOption("--cron <EXPR>")]
        [Description("更新 Cron 表达式")]
        public string? CronExpression { get; set; }

        [CommandOption("--interval <MINUTES>")]
        [Description("更新 Simple 触发器间隔分钟数（>= 1）")]
        public double? IntervalMinutes { get; set; }

        [CommandOption("--repeat <COUNT>")]
        [Description("更新 Simple 触发器重复次数（-1 为无限）")]
        public int? RepeatCount { get; set; }

        [CommandOption("--use-boot-time <BOOL>")]
        [Description("更新 Simple 触发器是否以系统开机时间为锚点")]
        public bool? UseBootTime { get; set; }

        [CommandOption("--cmd-name <NAME>")]
        [Description("更新命令名称")]
        public string? CommandName { get; set; }

        [CommandOption("--cmd-type <TYPE>")]
        [Description("更新命令类型（PowerShell, Python, Node.js, Bash, Cmd, VBScript, C#）")]
        public string? CommandType { get; set; }

        [CommandOption("--cmd <CONTENT>")]
        [Description("更新命令脚本内容")]
        public string? CommandContent { get; set; }

        [CommandOption("--cmd-file <FILE>")]
        [Description("从脚本文件读取并更新命令内容（作为内联脚本保存）")]
        public string? CommandFile { get; set; }

        [CommandOption("--file <PATH>")]
        [Description("更新物理脚本文件路径（启用脚本文件执行模式，路径将自动归一化为绝对路径保存）")]
        public string? FilePath { get; set; }

        [CommandOption("--script-mode|--mode <MODE>")]
        [Description("更新执行模式（Inline: 脚本内容, File: 物理脚本文件）")]
        public string? ScriptMode { get; set; }

        [CommandOption("--interpreter <VERSION_OR_PATH>")]
        [Description("更新解释器版本名称或路径")]
        public string? Interpreter { get; set; }

        [CommandOption("--cmd-desc|--cmd-description <DESC>")]
        [Description("更新命令自身描述")]
        public string? CommandDescription { get; set; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var existingTask = await taskService.GetTaskAsync(settings.Name, settings.Group, cancellationToken);
        if (existingTask == null)
        {
            CliOutputFormatter.PrintError($"未找到任务 '{settings.Group}.{settings.Name}'", settings.Json);
            return 1;
        }

        var existingCommand = CommandModel.DeserializeFromJson(existingTask.CommandJson) ?? new CommandModel { Name = "命令1" };
        var existingTrigger = existingTask.Triggers.FirstOrDefault();

        if (settings.ScriptMode != null)
        {
            if (string.IsNullOrWhiteSpace(settings.ScriptMode) || !ScriptModes.IsValid(settings.ScriptMode))
            {
                CliOutputFormatter.PrintError($"无效的执行模式 '{settings.ScriptMode}'，仅支持 '{ScriptModes.Inline}' 或 '{ScriptModes.File}'", settings.Json);
                return 2;
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.FilePath) && !string.IsNullOrWhiteSpace(settings.CommandContent))
        {
            CliOutputFormatter.PrintError("参数 --file 与 --cmd 互斥，请仅指定其中之一", settings.Json);
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(settings.FilePath) && !string.IsNullOrWhiteSpace(settings.CommandFile))
        {
            CliOutputFormatter.PrintError("参数 --file 与 --cmd-file 互斥，请仅指定其中之一", settings.Json);
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(settings.CommandFile) && string.Equals(settings.ScriptMode, ScriptModes.File, StringComparison.OrdinalIgnoreCase))
        {
            CliOutputFormatter.PrintError("参数 --cmd-file（从文件读取代码文本）与模式 --mode File 冲突，请直接使用 --file <PATH> 指定脚本文件路径", settings.Json);
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(settings.FilePath) && string.Equals(settings.ScriptMode, ScriptModes.Inline, StringComparison.OrdinalIgnoreCase))
        {
            CliOutputFormatter.PrintError("参数 --file 与模式 --mode Inline 冲突，指定 --file 时模式必须为 File（或省略 --mode）", settings.Json);
            return 2;
        }

        var cmdContent = existingCommand.Content;
        var resolvedMode = existingCommand.ScriptMode;

        if (!string.IsNullOrWhiteSpace(settings.FilePath))
        {
            resolvedMode = ScriptModes.File;
            cmdContent = Path.GetFullPath(settings.FilePath);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(settings.ScriptMode))
            {
                resolvedMode = ScriptModes.Normalize(settings.ScriptMode);
            }

            if (!string.IsNullOrWhiteSpace(settings.CommandContent))
            {
                cmdContent = resolvedMode == ScriptModes.File
                    ? ScriptModes.NormalizeScriptCommandLine(settings.CommandContent)
                    : settings.CommandContent;
            }
            else if (!string.IsNullOrWhiteSpace(settings.CommandFile))
            {
                if (!File.Exists(settings.CommandFile))
                {
                    CliOutputFormatter.PrintError($"脚本文件不存在: {settings.CommandFile}", settings.Json);
                    return 2;
                }
                cmdContent = await File.ReadAllTextAsync(settings.CommandFile, cancellationToken);
                if (string.IsNullOrWhiteSpace(settings.ScriptMode))
                {
                    resolvedMode = ScriptModes.Inline;
                }
            }
        }

        var cmdType = !string.IsNullOrWhiteSpace(settings.CommandType)
            ? CommandTypes.Normalize(settings.CommandType)
            : existingCommand.Type;

        var interpreter = existingCommand.InterpreterVersion;
        if (settings.Interpreter != null || !string.IsNullOrWhiteSpace(settings.CommandType))
        {
            var allTools = await toolService.GetAllToolsAsync(cancellationToken);
            interpreter = TaskCreateCommand.ResolveInterpreterVersion(cmdType, settings.Interpreter, allTools);
        }

        var updatedCommand = new CommandModel
        {
            Id = existingCommand.Id,
            Name = settings.CommandName ?? existingCommand.Name,
            Type = cmdType,
            Content = cmdContent,
            ScriptMode = resolvedMode,
            InterpreterVersion = interpreter,
            Description = settings.CommandDescription ?? existingCommand.Description,
            CreatedAt = existingCommand.CreatedAt,
            UpdatedAt = DateTime.UtcNow
        };

        var targetTriggerType = settings.TriggerType ?? existingTask.ScheduleType;
        var targetPriority = settings.Priority ?? existingTask.Priority;
        var targetUseBootTime = settings.UseBootTime ?? existingTask.UseBootTime;
        var targetDesc = settings.Description ?? existingTask.Description;

        var triggerChanged = settings.HasRandomOptions || settings.TriggerType.HasValue ||
                             !string.IsNullOrWhiteSpace(settings.CronExpression) ||
                             settings.IntervalMinutes.HasValue ||
                             settings.RepeatCount.HasValue ||
                             settings.UseBootTime.HasValue;

        if (settings.HasRandomOptions && targetTriggerType != TriggerType.Random)
        {
            CliOutputFormatter.PrintError("随机调度参数必须配合 --trigger-type Random 使用。", settings.Json);
            return 2;
        }

        string? resolvedCron = null;
        double resolvedIntervalMins = 30;
        int resolvedRepeatCount = -1;

        if (triggerChanged)
        {
            if (targetTriggerType == TriggerType.Cron)
            {
                resolvedCron = settings.CronExpression ?? existingTrigger?.CronExpression ?? existingTrigger?.TriggerDisplay;
                if (string.IsNullOrWhiteSpace(resolvedCron) || resolvedCron == "启动时运行")
                {
                    CliOutputFormatter.PrintError("切换或更新 Cron 触发器时必须指定 --cron <表达式>", settings.Json);
                    return 2;
                }

                var normalizedCron = TaskSchedulerService.NormalizeCronExpression(resolvedCron);
                if (!Quartz.CronExpression.IsValidExpression(normalizedCron))
                {
                    CliOutputFormatter.PrintError($"无效的 Cron 表达式: '{resolvedCron}'。支持标准 5 字段（如 '*/5 * * * *'）或 Quartz 6-7 字段格式（如 '0 */5 * * * ?'）。", settings.Json);
                    return 2;
                }
            }
            else if (targetTriggerType == TriggerType.Simple)
            {
                resolvedIntervalMins = settings.IntervalMinutes ?? existingTrigger?.RepeatInterval?.TotalMinutes ?? 30;
                if (resolvedIntervalMins < 1)
                {
                    CliOutputFormatter.PrintError("Simple 触发器间隔时间不能小于 1 分钟", settings.Json);
                    return 2;
                }
                resolvedRepeatCount = settings.RepeatCount ?? existingTrigger?.RepeatCount ?? -1;
            }
        }

        var now = DateTime.UtcNow.ToString("O");
        var createdAt = existingTask.CreatedAt?.ToUniversalTime().ToString("O") ?? now;

        RandomScheduleOptions? randomOptions = null;
        try
        {
            if (targetTriggerType == TriggerType.Random && triggerChanged)
                randomOptions = settings.ResolveRandomOptions(existingTask.PendingRandomSchedule ?? existingTask.RandomSchedule);
        }
        catch (ArgumentException ex) { CliOutputFormatter.PrintError(ex.Message, settings.Json); return 2; }

        var jobData = new Dictionary<string, object?>
        {
            { "Command", JsonSerializer.Serialize(updatedCommand) },
            { "Priority", targetPriority.ToString() },
            { "UseBootTime", targetUseBootTime.ToString() },
            { "RunOnStartup", (targetTriggerType == TriggerType.OnStartup).ToString() },
            { "CreatedAt", createdAt },
            { "UpdatedAt", now }
        };

        try
        {
            await taskService.UpdateTaskAsync(existingTask.Name, existingTask.Group, new TaskUpdateRequest
            {
                Description = targetDesc,
                JobData = jobData,
                ExpectedVersion = existingTask.Version,
                Schedule = triggerChanged ? new TaskCreateRequest
                {
                    TriggerType = targetTriggerType,
                    CronExpression = resolvedCron ?? string.Empty,
                    RepeatCount = resolvedRepeatCount,
                    RepeatInterval = TimeSpan.FromMinutes(resolvedIntervalMins),
                    UseBootTime = targetUseBootTime,
                    RandomSchedule = randomOptions
                } : null
            }, cancellationToken);

            CliOutputFormatter.PrintSuccess($"任务 '{existingTask.Group}.{existingTask.Name}' 更新成功", settings.Json);
            return 0;
        }
        catch (Exception ex)
        {
            CliOutputFormatter.PrintError($"更新任务失败: {ex.Message}", settings.Json);
            return 1;
        }
    }
}
