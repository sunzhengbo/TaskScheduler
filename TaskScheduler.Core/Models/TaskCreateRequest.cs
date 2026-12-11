namespace TaskScheduler.Core.Models;

public class TaskCreateRequest
{
    public string Name { get; set; } = string.Empty;
    public string Group { get; set; } = "DEFAULT";
    public string? Description { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Type JobType { get; set; } = typeof(Jobs.CommandJob);
    public IDictionary<string, object?>? JobData { get; set; }
    public TriggerType TriggerType { get; set; }
    public int RepeatCount { get; set; }
    public TimeSpan RepeatInterval { get; set; }
    public string CronExpression { get; set; } = string.Empty;
    public string TimeZoneId { get; set; } = "UTC";
    public bool UseBootTime { get; set; }
    public RandomScheduleOptions? RandomSchedule { get; set; }
}
