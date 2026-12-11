namespace TaskScheduler.Core.Models;

public sealed record RandomDaySummary(DateOnly Date, string Outcome, string? Reason)
{
    public string Display => Outcome switch
    {
        "Generated" => "今日计划已生成",
        "NotSelected" => "今天未选中，不安排执行",
        "Cancelled" => "今日剩余计划已取消",
        _ => Reason == "SystemTimeZoneChanged" ? "系统时区已修改，今日剩余计划已跳过" : Reason ?? "今日计划已跳过"
    };
}

/// <summary>一次编辑读取到的任务身份和控制版本。</summary>
public sealed record TaskVersion(string? TaskInstanceId, string? ScheduleId, long ControlVersion);

public sealed class RandomScheduleState
{
    public string ScheduleId { get; set; } = Guid.NewGuid().ToString("N");
    public string TaskInstanceId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Group { get; set; } = "DEFAULT";
    public string Lifecycle { get; set; } = "Provisioning";
    public bool IsPaused { get; set; }
    public long ControlVersion { get; set; } = 1;
    public RandomScheduleOptions ActiveRule { get; set; } = new();
    public long ActiveSourceVersion { get; set; } = 1;
    public RandomScheduleOptions? PendingRule { get; set; }
    public long? PendingSourceVersion { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public TaskCreateRequest? Bootstrap { get; set; }
    public DateTimeOffset? LastRandomStartUtc { get; set; }
    public string? TimeContext { get; set; }
    public TaskVersion Version => new(TaskInstanceId, ScheduleId, ControlVersion);
}

public sealed class RandomOccurrence
{
    public string OccurrenceId { get; set; } = Guid.NewGuid().ToString("N");
    public string PlanId { get; set; } = string.Empty;
    public string ScheduleId { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public DateOnly BusinessDate { get; set; }
    public DateTimeOffset ScheduledUtc { get; set; }
    public DateTimeOffset WindowEndUtc { get; set; }
    public bool BackfillAllowed { get; set; }
    public string State { get; set; } = "Pending";
    public string? Reason { get; set; }
    public DateTimeOffset? ClaimedUtc { get; set; }
    public string? ClaimToken { get; set; }
    public DateTimeOffset LocalScheduledTime => ScheduledUtc.ToLocalTime();
    public string StateDisplay => State switch
    {
        "Pending" => "待执行",
        "Claimed" => "执行中",
        "Completed" => "已完成",
        "Failed" => "失败",
        "Skipped" => "已跳过",
        "Cancelled" => "已取消",
        _ => "结果未知"
    };
}

public sealed class ScheduleConversion
{
    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Group { get; set; } = "DEFAULT";
    public string? SourceScheduleId { get; set; }
    public string? TaskInstanceId { get; set; }
    public string? TargetScheduleId { get; set; }
    public string Stage { get; set; } = "Prepared";
    public string? LastError { get; set; }
    public TaskCreateRequest Target { get; set; } = new();
    public TaskCreateRequest? Source { get; set; }
}
