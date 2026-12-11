using TaskScheduler.Core.Models;

namespace TaskScheduler.Core.Services;

/// <summary>不访问存储及调度器的秒级随机计划生成器。</summary>
public sealed class RandomScheduleGenerator
{
    public IReadOnlyList<DateTimeOffset> Generate(RandomScheduleOptions options, DateOnly date, TimeZoneInfo zone, Random? random = null)
    {
        options = options.Validate();
        if (!options.Includes(date)) return [];
        var start = date.ToDateTime(options.StartTime);
        var end = date.ToDateTime(options.EndTime);
        // 逐分钟检查覆盖内部夏令时转换，而不只检查两个端点。
        for (var cursor = start; cursor < end; cursor = cursor.AddMinutes(1))
            if (zone.IsInvalidTime(cursor) || zone.IsAmbiguousTime(cursor) || zone.GetUtcOffset(cursor) != zone.GetUtcOffset(start)) return [];
        random ??= Random.Shared;
        var total = (int)(end - start).TotalSeconds;
        var gap = (int)options.MinimumInterval.TotalSeconds;
        var count = options.DailyCount;
        var compressed = total - (count - 1) * (Math.Max(1, gap) - 1);
        var samples = new HashSet<int>();
        // Floyd 抽样：恰好 N 步，无放回且只使用 O(N) 空间。
        for (var j = compressed - count; j < compressed; j++)
        {
            var candidate = random.Next(j + 1);
            if (!samples.Add(candidate)) samples.Add(j);
        }
        return samples.Order().Select((value, index) => new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            start.AddSeconds(value + index * (Math.Max(1, gap) - 1)), zone), TimeSpan.Zero)).ToArray();
    }
}
