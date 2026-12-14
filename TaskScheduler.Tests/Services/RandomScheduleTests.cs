using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Quartz;

using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;
using TaskScheduler.Tests.Fixtures;

namespace TaskScheduler.Tests.Services;

public sealed class RandomScheduleTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public void Generator_SatisfiesHalfOpenWindowAndMinimumGap()
    {
        var options = new RandomScheduleOptions { StartTime = new(8, 0), EndTime = new(9, 0), DailyCount = 100, MinimumInterval = TimeSpan.FromSeconds(36) };
        for (var seed = 0; seed < 40; seed++)
        {
            var times = new RandomScheduleGenerator().Generate(options, new DateOnly(2026, 12, 10), TimeZoneInfo.Utc, new Random(seed));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(times, Has.Count.EqualTo(100));
                Assert.That(times.Distinct().Count(), Is.EqualTo(100));
                Assert.That(times.All(t => t.Hour == 8), Is.True);
                Assert.That(times.Zip(times.Skip(1), (a, b) => b - a).All(gap => gap >= options.MinimumInterval), Is.True);
            }
        }
    }

    [Test]
    public void Validation_RejectsExcessAverageGapAndNormalizesSingleRun()
    {
        var rule = new RandomScheduleOptions { StartTime = new(8, 0), EndTime = new(9, 0), DailyCount = 3, MinimumInterval = TimeSpan.FromMinutes(20) };
        Assert.DoesNotThrow(() => rule.Validate());
        Assert.Throws<ArgumentException>(() => (rule with { MinimumInterval = TimeSpan.FromMinutes(20) + TimeSpan.FromSeconds(1) }).Validate());
        Assert.Throws<ArgumentException>(() => (rule with { DaysOfWeek = [] }).Validate());
        Assert.That((rule with { DailyCount = 1 }).Validate().MinimumInterval, Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public async Task Repository_PlanIsStableAndExpiredWithoutJobIsTerminal()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        var state = new RandomScheduleState { Name = "稳定计划", Lifecycle = "Ready", ActiveRule = new() { DailyCount = 3, MinimumInterval = TimeSpan.FromMinutes(1) } };
        await repository.SaveAsync(state);
        var date = new DateOnly(2026, 12, 10);
        await repository.EnsureDayAsync(state, date, clock.Now, TimeZoneInfo.Utc);
        var before = await repository.GetOccurrencesAsync(state.ScheduleId);
        await repository.EnsureDayAsync(state, date, clock.Now, TimeZoneInfo.Utc);
        var after = await repository.GetOccurrencesAsync(state.ScheduleId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Select(o => o.OccurrenceId), Is.EqualTo(before.Select(o => o.OccurrenceId)));
            Assert.That(after.Select(o => o.ScheduledUtc), Is.EqualTo(before.Select(o => o.ScheduledUtc)));
        }
        clock.Now = clock.Now.AddDays(1);
        var expired = await repository.ExpireAsync();
        var allSkipped = (await repository.GetOccurrencesAsync(state.ScheduleId, date)).All(o => o.State == "Skipped");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expired, Is.EqualTo(3));
            Assert.That(allSkipped, Is.True);
        }
    }

    [Test]
    public async Task Repository_ClaimIsExclusiveAndAtFiveSecondBoundary()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        var state = new RandomScheduleState { Name = "领取", Lifecycle = "Ready", ActiveRule = new() { DailyCount = 2, MinimumInterval = TimeSpan.FromMinutes(10) } };
        await repository.SaveAsync(state);
        await repository.EnsureDayAsync(state, new(2026, 12, 10), clock.Now, TimeZoneInfo.Utc);
        var occurrence = (await repository.GetOccurrencesAsync(state.ScheduleId))[0];
        clock.Now = occurrence.ScheduledUtc.AddSeconds(5);
        var token = await repository.ClaimAsync(state.ScheduleId, occurrence.OccurrenceId, state.TaskInstanceId, "owner");
        var duplicateToken = await repository.ClaimAsync(state.ScheduleId, occurrence.OccurrenceId, state.TaskInstanceId, "owner");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(token, Is.Not.Null);
            Assert.That(duplicateToken, Is.Null);
        }
        await repository.FinishAsync(occurrence.OccurrenceId, token!, true);
        var finalState = (await repository.GetOccurrencesAsync(state.ScheduleId)).Single(o => o.OccurrenceId == occurrence.OccurrenceId).State;
        Assert.That(finalState, Is.EqualTo("Completed"));
    }

    [Test]
    public async Task Repository_CancellingTodayAlsoReplacesFutureWithoutRecreatingToday()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        var state = new RandomScheduleState { Name = "取消今天", Lifecycle = "Ready" };
        await repository.SaveAsync(state);
        var today = new DateOnly(2026, 12, 10);
        await repository.EnsureDayAsync(state, today, clock.Now, TimeZoneInfo.Utc);
        await repository.EnsureDayAsync(state, today.AddDays(1), clock.Now, TimeZoneInfo.Utc);
        state.ControlVersion++;
        await repository.SaveAsync(state, 1, today, true);
        await repository.EnsureDayAsync(state, today, clock.Now, TimeZoneInfo.Utc);
        var todayState = (await repository.GetOccurrencesAsync(state.ScheduleId, today)).Single().State;
        var tomorrowOccurrences = await repository.GetOccurrencesAsync(state.ScheduleId, today.AddDays(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(todayState, Is.EqualTo("Cancelled"));
            Assert.That(tomorrowOccurrences, Is.Empty);
        }
    }

    [Test]
    public async Task Coordinator_StaleCompletedConversionCannotDeleteSameNameNewJob()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        var scheduler = await QuartzSchedulerBuilder.Create(q => q.ConfigureScheduler(o => o.InstanceName = Guid.NewGuid().ToString("N"))).BuildScheduler();
        try
        {
            var coordinator = new RandomScheduleCoordinator(scheduler, repository, new TaskMutationGate(fixture.DatabaseProvider, clock), clock, NullLogger<RandomScheduleCoordinator>.Instance);
            var operation = new ScheduleConversion { Name = "重建", TaskInstanceId = "old", Stage = "Completed" };
            await repository.SaveConversionAsync(operation);
            var job = JobBuilder.Create<NoopJob>().WithIdentity(operation.Name, operation.Group).UsingJobData(RandomScheduleCoordinator.InstanceKey, "new").StoreDurably().Build();
            await scheduler.AddJob(job, new AddJobOptions());
            await coordinator.RecoverConversionAsync(operation.OperationId, false);
            Assert.That((await scheduler.GetJobDetail(job.Key))!.JobDataMap.GetString(RandomScheduleCoordinator.InstanceKey), Is.EqualTo("new"));
        }
        finally { await scheduler.Shutdown(); }
    }

    public sealed class NoopJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Test]
    public async Task StoreSupportsOneHundredTasksWithTwoFullDays()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        for (var i = 0; i < 100; i++)
        {
            var state = new RandomScheduleState { Name = $"规模{i}", Lifecycle = "Ready", ActiveRule = new() { StartTime = new(8, 0), EndTime = new(9, 0), DailyCount = 100, MinimumInterval = TimeSpan.FromSeconds(1) } };
            await repository.SaveAsync(state);
            await repository.EnsureDayAsync(state, new(2026, 12, 10), clock.Now, TimeZoneInfo.Utc);
            await repository.EnsureDayAsync(state, new(2026, 12, 11), clock.Now, TimeZoneInfo.Utc);
        }
        var scheduleCount = await repository.GetAllAsync();
        var nextTimeCount = await repository.GetNextTimesAsync();
        await using var pooled = await fixture.DatabaseProvider.GetConnectionAsync();
        using var count = pooled.Connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM random_schedule_occurrences";
        var occurrenceCount = Convert.ToInt32(await count.ExecuteScalarAsync());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduleCount, Has.Count.EqualTo(100));
            Assert.That(nextTimeCount, Has.Count.EqualTo(100));
            Assert.That(occurrenceCount, Is.EqualTo(20000));
        }
    }

    [Test]
    public async Task MutationGateIsExclusiveAcrossProcessesAndReleasesWithHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new TestDatabaseFixture();
        var gate = new TaskMutationGate(fixture.DatabaseProvider, TimeProvider.System);
        var lease = await gate.EnterAsync("跨进程", "DEFAULT");
        var path = ((FileStream)lease).Name.Replace("'", "''", StringComparison.Ordinal);
        async Task<int> Probe()
        {
            var start = new System.Diagnostics.ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
            start.ArgumentList.Add($"try {{ $f=[IO.FileStream]::new('{path}',[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None); $f.Dispose(); exit 0 }} catch [IO.IOException] {{ exit 23 }}");
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        try { Assert.That(await Probe(), Is.EqualTo(23)); }
        finally { await lease.DisposeAsync(); }
        Assert.That(await Probe(), Is.Zero);
    }

    private static TimeZoneInfo DstZone() => TimeZoneInfo.CreateCustomTimeZone("随机测试时区", TimeSpan.FromHours(-5), "测试", "标准", "夏令",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday))]);

    [Test]
    public void GeneratorSkipsDstAnomaliesButDoesNotIncludeExclusiveEnd()
    {
        var generator = new RandomScheduleGenerator();
        var zone = DstZone();
        var rule = new RandomScheduleOptions { StartTime = new(1, 0), EndTime = new(4, 0) };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(generator.Generate(rule, new(2026, 3, 8), zone), Is.Empty);
            Assert.That(generator.Generate(rule, new(2026, 11, 1), zone), Is.Empty);
            Assert.That(generator.Generate(rule with { StartTime = new(0, 0), EndTime = new(2, 0) }, new(2026, 3, 8), zone), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task RepositoryConvertsExclusiveDstBoundaryUsingWindowOffset()
    {
        using var fixture = new TestDatabaseFixture();
        var clock = new Clock(new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero));
        var repository = new RandomScheduleRepository(fixture.DatabaseProvider, new RandomScheduleGenerator(), clock);
        var state = new RandomScheduleState { Name = "排他端点", Lifecycle = "Ready", ActiveRule = new() { StartTime = new(0, 0), EndTime = new(2, 0) } };
        await repository.SaveAsync(state);
        await repository.EnsureDayAsync(state, new(2026, 3, 8), clock.Now, DstZone());
        var occurrence = (await repository.GetOccurrencesAsync(state.ScheduleId, new(2026, 3, 8))).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(occurrence.WindowEndUtc, Is.EqualTo(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero)));
            Assert.That(occurrence.ScheduledUtc, Is.LessThan(occurrence.WindowEndUtc));
        }
    }
}
