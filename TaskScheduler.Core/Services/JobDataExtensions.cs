using Quartz;

namespace TaskScheduler.Core.Services;

internal static class JobDataExtensions
{
    // Quartz GetString 对缺少的键抛异常，旧任务没有新增的身份/来源字段。
    public static string? GetOptionalString(this JobDataMap data, string key) => data.TryGetValue(key, out var value) ? value?.ToString() : null;
}
