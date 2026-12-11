using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskScheduler.Core.Models;

/// <summary>
/// 任务导出/导入模型，包含任务基本信息、触发器配置和单个命令。
/// 用于任务的整体导出（JSON 文件）和剪贴板复制/粘贴。
/// </summary>
public class TaskExportModel
{
    public const int CurrentVersion = 3;

    [JsonPropertyName("randomSchedule")]
    public RandomScheduleOptions? RandomSchedule { get; set; }

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("group")]
    public string Group { get; set; } = "DEFAULT";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("triggerType")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TriggerType TriggerType { get; set; }

    [JsonPropertyName("repeatCount")]
    public int RepeatCount { get; set; }

    [JsonPropertyName("repeatInterval")]
    public string RepeatInterval { get; set; } = "00:05:00";

    [JsonPropertyName("cronExpression")]
    public string CronExpression { get; set; } = string.Empty;

    [JsonPropertyName("useBootTime")]
    public bool UseBootTime { get; set; }

    [JsonPropertyName("priority")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TaskPriority Priority { get; set; } = TaskPriority.Normal;

    [JsonPropertyName("command")]
    public CommandExportModel Command { get; set; } = new();

    /// <summary>
    /// 从 ScheduledTaskDetail 构建导出模型。
    /// </summary>
    public static TaskExportModel FromTask(ScheduledTaskDetail task, string commandJson)
    {
        var trigger = task.Triggers.Count > 0 ? task.Triggers[0] : null;
        var command = new CommandExportModel();

        var cmd = CommandModel.DeserializeFromJson(commandJson);
        if (cmd != null)
        {
            command = new CommandExportModel
            {
                Name = cmd.Name,
                Type = cmd.Type,
                Content = cmd.Content,
                InterpreterVersion = cmd.InterpreterVersion,
                Description = cmd.Description,
                ScriptMode = cmd.ScriptMode
            };
        }

        return new TaskExportModel
        {
            Name = task.Name,
            Group = task.Group,
            Description = task.Description,
            TriggerType = task.ScheduleType == TriggerType.Random ? TriggerType.Random : trigger?.Type ?? task.ScheduleType,
            RandomSchedule = task.PendingRandomSchedule ?? task.RandomSchedule,
            RepeatCount = trigger?.RepeatCount ?? 0,
            RepeatInterval = trigger?.RepeatInterval?.ToString() ?? "00:05:00",
            CronExpression = trigger?.CronExpression ?? string.Empty,
            UseBootTime = task.UseBootTime,
            Priority = task.Priority,
            Command = command
        };
    }

    /// <summary>
    /// 序列化为格式化的 JSON 字符串。
    /// </summary>
    public string ToJson()
    {
        return JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 从 JSON 字符串反序列化导出模型。
    /// </summary>
    public static TaskExportModel? FromJson(string json)
    {
        try
        {
            var model = JsonSerializer.Deserialize<TaskExportModel>(json);
            if (model == null || model.Version is < 1 or > CurrentVersion || !Enum.IsDefined(model.TriggerType)) return null;
            if (model.TriggerType == TriggerType.Random)
                model.RandomSchedule = (model.RandomSchedule ?? throw new ArgumentException("缺少随机调度规则。")).Validate();
            return model;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
