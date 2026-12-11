namespace TaskScheduler.Core.Models;

public enum ManualExecutionStatus { Accepted, Rejected, NotSent, Unknown }

/// <summary>人工调用的身份和每次独立的请求编号。</summary>
public sealed record ManualExecutionRequest
{
    public int ProtocolVersion { get; init; } = 1;
    public string RequestId { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = string.Empty;
    public string Group { get; init; } = "DEFAULT";
    public TaskVersion? ExpectedVersion { get; init; }
}

public sealed record ManualExecutionResult(ManualExecutionStatus Status, string RequestId, string? ErrorCode = null, string? Message = null)
{
    public string Display => Status switch
    {
        ManualExecutionStatus.Accepted => "请求已接受",
        ManualExecutionStatus.Rejected => $"请求已拒绝：{Message}",
        ManualExecutionStatus.NotSent => "请求尚未发送，后台调度器未连接",
        _ => "执行结果未知，请查看本次执行记录"
    };
}
