using System.Globalization;

namespace TaskScheduler.Core.Models;

/// <summary>系统本地时间下的每日随机调度规则。</summary>
public sealed record RandomScheduleOptions
{
    public int[] DaysOfWeek { get; init; } = [1, 2, 3, 4, 5, 6, 7];
    public TimeOnly StartTime { get; init; } = new(8, 30);
    public TimeOnly EndTime { get; init; } = new(9, 0);
    public int DailyCount { get; init; } = 1;
    public TimeSpan MinimumInterval { get; init; } = TimeSpan.Zero;
    public bool BackfillMissedOnce { get; init; }

    /// <summary>返回经校验和规范化的规则。</summary>
    public RandomScheduleOptions Validate()
    {
        if (DaysOfWeek is not { Length: > 0 } || DaysOfWeek.Any(d => d is < 1 or > 7))
            throw new ArgumentException("执行星期至少选择一天，编号应为周一至周日的 1～7。");
        if (StartTime >= EndTime || StartTime.Second != 0 || EndTime.Second != 0 ||
            StartTime.Ticks % TimeSpan.TicksPerMinute != 0 || EndTime.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("开始时间必须早于结束时间，精确到分钟且不跨午夜。");
        if (DailyCount is < 1 or > 100)
            throw new ArgumentException("每日次数必须为 1～100。");
        if (BackfillMissedOnce && DailyCount != 1)
            throw new ArgumentException("错过补签仅适用于每日执行一次。");
        var maximum = Math.Floor((EndTime - StartTime).TotalSeconds / DailyCount);
        if (DailyCount > 1 && (MinimumInterval.TotalSeconds < 1 ||
            MinimumInterval.Ticks % TimeSpan.TicksPerSecond != 0 || MinimumInterval.TotalSeconds > maximum))
            throw new ArgumentException($"最小间隔必须为正整数秒，当前最多 {maximum:0} 秒。");
        return this with { DaysOfWeek = DaysOfWeek.Distinct().Order().ToArray(), MinimumInterval = DailyCount == 1 ? TimeSpan.Zero : MinimumInterval };
    }

    public bool Includes(DateOnly date) => DaysOfWeek.Contains(((int)date.DayOfWeek + 6) % 7 + 1);

    public DateOnly NextDate(DateOnly after)
    {
        for (var i = 1; i <= 7; i++)
            if (Includes(after.AddDays(i))) return after.AddDays(i);
        throw new InvalidOperationException("未配置执行星期。");
    }

    public string Display => $"随机调度 · 周{string.Join("、", DaysOfWeek.Select(d => "一二三四五六日"[d - 1]))} {StartTime:HH:mm}～{EndTime:HH:mm} · 每日 {DailyCount} 次" +
        (DailyCount > 1 ? $" · 最小间隔 {MinimumInterval:c}" : BackfillMissedOnce ? " · 错过补签（当天内）" : " · 错过跳过");

    public static RandomScheduleOptions Parse(string? days, string? start, string? end, int? count, string? interval,
        RandomScheduleOptions? existing = null, bool? backfillMissedOnce = null)
    {
        var baseline = existing ?? new RandomScheduleOptions();
        try
        {
            return (baseline with
            {
                DaysOfWeek = days == null ? baseline.DaysOfWeek : days.Split(',').Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture)).ToArray(),
                StartTime = start == null ? baseline.StartTime : TimeOnly.ParseExact(start, "HH:mm", CultureInfo.InvariantCulture),
                EndTime = end == null ? baseline.EndTime : TimeOnly.ParseExact(end, "HH:mm", CultureInfo.InvariantCulture),
                DailyCount = count ?? baseline.DailyCount,
                MinimumInterval = interval == null ? baseline.MinimumInterval : TimeSpan.ParseExact(interval, "c", CultureInfo.InvariantCulture),
                BackfillMissedOnce = backfillMissedOnce ?? ((count ?? baseline.DailyCount) == 1 && baseline.BackfillMissedOnce)
            }).Validate();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ArgumentException("随机参数格式错误：星期用 1,2,3，时间用 HH:mm，间隔用 HH:mm:ss。", ex);
        }
    }
}
