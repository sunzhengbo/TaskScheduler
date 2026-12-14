using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Quartz;
using Spectre.Console.Cli;

using TaskScheduler.Cli.Commands.Task;
using TaskScheduler.Cli.Infrastructure;
using TaskScheduler.Core;
using TaskScheduler.Core.Models;
using TaskScheduler.Core.Services;

namespace TaskScheduler.Tests.Services;

[NonParallelizable]
public sealed class RandomScheduleIntegrationTests
{
    private ServiceProvider _provider = null!;
    private IScheduler _scheduler = null!;
    private ITaskSchedulerService _tasks = null!;
    private string _directory = string.Empty;

    private sealed class SilentIpc : IIpcSyncService
    {
        public event Action<SyncMessage>? MessageReceived { add { } remove { } }
        public void StartServer() { }
        public void Dispose() { }
        public Task NotifyAsync(SyncEventType type, string? jobName = null, string? jobGroup = null, string? key = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RequestTriggerJobNowAsync(string jobName, string jobGroup, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class SafeExecutor : ICommandExecutor
    {
        public Task<CommandResult> ExecuteCommandAsync(CommandModel model, CancellationToken ct = default, string? envVariables = null) => Task.FromResult(new CommandResult(0, model.Content, string.Empty));
        public Task<CommandResult> ExecuteCommandAsync(string command, string type, string? interpreter = null, CancellationToken ct = default, string? envVariables = null, string? scriptMode = null) => Task.FromResult(new CommandResult(0, command, string.Empty));
    }

    [SetUp]
    public async Task SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "RandomSchedule_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = $"Data Source={Path.Combine(_directory, "test.db")}",
            ["Instance"] = "RandomScheduleTest"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        services.AddTaskScheduler(configuration);
        services.AddQuartz(q => q.ConfigureScheduler(o => o.InstanceName = "RandomTest_" + Guid.NewGuid().ToString("N")));
        services.AddSingleton<IIpcSyncService, SilentIpc>();
        services.AddSingleton<ICommandExecutor, SafeExecutor>();
        _provider = services.BuildServiceProvider();
        _provider.InitDb();
        _scheduler = await _provider.GetRequiredService<ISchedulerFactory>().GetScheduler();
        _tasks = _provider.GetRequiredService<ITaskSchedulerService>();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _scheduler.Shutdown();
        await _provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, true);
    }

    private static TaskCreateRequest Definition(string name, TriggerType type = TriggerType.Random) => new()
    {
        Name = name,
        TriggerType = type,
        RandomSchedule = new(),
        RepeatCount = -1,
        RepeatInterval = TimeSpan.FromMinutes(10),
        CronExpression = "0 0 12 * * ?",
        JobData = new Dictionary<string, object?> { ["Command"] = System.Text.Json.JsonSerializer.Serialize(new CommandModel { Name = "安全测试", Type = CommandTypes.Cmd, Content = "本次输出" }) }
    };

    [Test]
    public async Task RandomReadPauseResumeAndMetadataEditPreservePlan()
    {
        await _tasks.CreateTaskAsync(Definition("随机"));
        var task = (await _tasks.GetTaskAsync("随机", "DEFAULT"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.ScheduleType, Is.EqualTo(TriggerType.Random));
            Assert.That(task.Triggers, Has.Count.EqualTo(1));
            Assert.That(task.FirstTrigger!.IsSynthetic, Is.True);
            Assert.That(task.IsEnabled, Is.True);
        }
        var ids = task.RandomOccurrences.Select(o => o.OccurrenceId).ToArray();
        await _tasks.UpdateTaskAsync(task.Name, task.Group, new TaskUpdateRequest { ExpectedVersion = task.Version, Description = "仅描述", Schedule = Definition(task.Name) });
        task = (await _tasks.GetTaskAsync(task.Name, task.Group))!;
        Assert.That(task.RandomOccurrences.Select(o => o.OccurrenceId), Is.EqualTo(ids));
        await _tasks.PauseTaskAsync(task.Name, task.Group, expectedVersion: task.Version);
        task = (await _tasks.GetTaskAsync(task.Name, task.Group))!;
        var pausedTriggers = await _scheduler.GetTriggersOfJob(new JobKey(task.Name, task.Group));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.IsEnabled, Is.False);
            Assert.That(pausedTriggers, Is.Empty);
        }
        await _tasks.ResumeTaskAsync(task.Name, task.Group, expectedVersion: task.Version);
        Assert.That((await _tasks.GetTaskAsync(task.Name, task.Group))!.IsEnabled, Is.True);
    }

    [Test]
    public async Task RecreateSameNameRejectsStaleEditAndManualRequest()
    {
        await _tasks.CreateTaskAsync(Definition("同名"));
        var old = (await _tasks.GetTaskAsync("同名", "DEFAULT"))!;
        await _tasks.DeleteTaskAsync(old.Name, old.Group, expectedVersion: old.Version);
        await _tasks.CreateTaskAsync(Definition("同名"));
        var current = (await _tasks.GetTaskAsync("同名", "DEFAULT"))!;
        Assert.That(current.TaskInstanceId, Is.Not.EqualTo(old.TaskInstanceId));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _tasks.UpdateTaskAsync(old.Name, old.Group, new TaskUpdateRequest { ExpectedVersion = old.Version, Description = "旧编辑" }));
        var request = new ManualExecutionRequest { Name = old.Name, Group = old.Group, ExpectedVersion = old.Version };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _tasks.ExecuteManualDirectAsync(request));
    }

    [TestCase(TriggerType.Cron)]
    [TestCase(TriggerType.Simple)]
    [TestCase(TriggerType.OnStartup)]
    public async Task ConversionsAndRequestLogsRemainUsableForLegacyTypes(TriggerType type)
    {
        await _tasks.CreateTaskAsync(Definition("转换", type));
        var task = (await _tasks.GetTaskAsync("转换", "DEFAULT"))!;
        var request = new ManualExecutionRequest { Name = task.Name, Group = task.Group, ExpectedVersion = task.Version };
        var log = await _tasks.ExecuteManualDirectAsync(request);
        var correlatedLog = await _provider.GetRequiredService<IExecutionLogService>().GetByRequestAsync(request.RequestId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Output, Is.EqualTo("本次输出"));
            Assert.That(correlatedLog?.ExecutionRequestId, Is.EqualTo(request.RequestId));
        }
        await _tasks.UpdateTaskAsync(task.Name, task.Group, new TaskUpdateRequest { ExpectedVersion = task.Version, Schedule = Definition(task.Name) });
        task = (await _tasks.GetTaskAsync(task.Name, task.Group))!;
        Assert.That(task.ScheduleType, Is.EqualTo(TriggerType.Random));
        await _tasks.UpdateTaskAsync(task.Name, task.Group, new TaskUpdateRequest { ExpectedVersion = task.Version, Schedule = Definition(task.Name, type) });
        Assert.That((await _tasks.GetTaskAsync(task.Name, task.Group))!.ScheduleType, Is.EqualTo(type));
    }

    [Test]
    public async Task DatabaseMigrationIsIdempotentAndAddsOldLogColumns()
    {
        var database = _provider.GetRequiredService<DatabaseProvider>();
        await using (var pooled = await database.GetConnectionAsync())
        {
            using var oldSchema = pooled.Connection.CreateCommand();
            oldSchema.CommandText = "DROP INDEX idx_exec_request; ALTER TABLE execution_logs DROP COLUMN execution_request_id; ALTER TABLE execution_logs DROP COLUMN task_instance_id; INSERT INTO execution_logs(job_name,job_group,start_time,status) VALUES('旧记录','DEFAULT','2026-12-10 00:00:00','Success')";
            await oldSchema.ExecuteNonQueryAsync();
        }
        _provider.InitDb();
        _provider.InitDb();
        Assert.That(await _provider.GetRequiredService<IExecutionLogService>().GetLogCountAsync(null, null, null), Is.EqualTo(1));
        var log = new ExecutionLog { JobName = "迁移", JobGroup = "DEFAULT", StartTime = DateTime.UtcNow, ExecutionRequestId = Guid.NewGuid().ToString("N") };
        var logs = _provider.GetRequiredService<IExecutionLogService>();
        await logs.RecordExecutionAsync(log);
        Assert.That(await logs.GetByRequestAsync(log.ExecutionRequestId), Is.Not.Null);
    }

    [Test]
    public async Task QuartzAutomaticClaimAndManualRequestUseRealJobPipeline()
    {
        await _tasks.CreateTaskAsync(Definition("真实管线"));
        var task = (await _tasks.GetTaskAsync("真实管线", "DEFAULT"))!;
        var occurrence = task.RandomOccurrences.Single();
        var database = _provider.GetRequiredService<DatabaseProvider>();
        await using (var pooled = await database.GetConnectionAsync())
        {
            using var command = pooled.Connection.CreateCommand();
            command.CommandText = "UPDATE random_schedule_occurrences SET state='Pending',scheduled_utc=@now,window_end_utc=@end WHERE occurrence_id=@id";
            command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@end", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@id", occurrence.OccurrenceId);
            await command.ExecuteNonQueryAsync();
        }
        await _scheduler.Start();
        var data = new JobDataMap
        {
            [RandomScheduleCoordinator.SourceKey] = "Random",
            [RandomScheduleCoordinator.InstanceKey] = task.TaskInstanceId!,
            [RandomScheduleCoordinator.ScheduleKey] = task.ScheduleId!,
            [RandomScheduleCoordinator.OccurrenceKey] = occurrence.OccurrenceId
        };
        await _scheduler.TriggerJob(new JobKey(task.Name, task.Group), data);
        var repository = _provider.GetRequiredService<RandomScheduleRepository>();
        for (var i = 0; i < 40 && (await repository.GetOccurrencesAsync(task.ScheduleId!, occurrence.BusinessDate)).Single().State != "Completed"; i++) await Task.Delay(100);
        var completedState = (await repository.GetOccurrencesAsync(task.ScheduleId!, occurrence.BusinessDate)).Single().State;
        Assert.That(completedState, Is.EqualTo("Completed"));
        var request = new ManualExecutionRequest { Name = task.Name, Group = task.Group, ExpectedVersion = task.Version };
        Assert.That((await _provider.GetRequiredService<ManualExecutionService>().SubmitAsync(request)).Status, Is.EqualTo(ManualExecutionStatus.Accepted));
        var logs = _provider.GetRequiredService<IExecutionLogService>();
        ExecutionLog? result = null;
        for (var i = 0; i < 40 && result == null; i++) { result = await logs.GetByRequestAsync(request.RequestId, task.TaskInstanceId); if (result == null) await Task.Delay(100); }
        var finalState = (await repository.GetOccurrencesAsync(task.ScheduleId!, occurrence.BusinessDate)).Single().State;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.Output, Is.EqualTo("本次输出"));
            Assert.That(finalState, Is.EqualTo("Completed"));
        }
    }

    [Test]
    public async Task CliCreateAndPartialUpdateParseRandomOptionsAtRealCommandBoundary()
    {
        CommandApp BuildApp()
        {
            var services = new ServiceCollection();
            services.AddSingleton(_provider.GetRequiredService<DatabaseProvider>());
            services.AddSingleton(_tasks);
            services.AddSingleton(_provider.GetRequiredService<IToolConfigService>());
            var app = new CommandApp(new TypeRegistrar(services));
            app.Configure(config => config.AddBranch("task", branch =>
            {
                branch.AddCommand<TaskCreateCommand>("create");
                branch.AddCommand<TaskUpdateCommand>("update");
            }));
            return app;
        }
        var app = BuildApp();
        var created = await app.RunAsync(["task", "create", "--name", "命令行", "--trigger-type", "Random", "--days", "1,2,3,4,5,6,7",
            "--window-start", "08:00", "--window-end", "09:00", "--daily-count", "3", "--min-interval", "00:05:00", "--cmd-type", "Cmd", "--cmd", "安全测试", "--json"]);
        Assert.That(created, Is.Zero);
        var task = (await _tasks.GetTaskAsync("命令行", "DEFAULT"))!;
        Assert.That(task.RandomSchedule?.DailyCount, Is.EqualTo(3));
        var updated = await BuildApp().RunAsync(["task", "update", "命令行", "--daily-count", "4", "--json"]);
        Assert.That(updated, Is.Zero);
        task = (await _tasks.GetTaskAsync("命令行", "DEFAULT"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.PendingRandomSchedule?.DailyCount, Is.EqualTo(4));
            Assert.That(task.PendingRandomSchedule?.MinimumInterval, Is.EqualTo(TimeSpan.FromMinutes(5)));
        }
        var export = TaskExportModel.FromTask(task, task.CommandJson);
        Assert.That(TaskExportModel.FromJson(export.ToJson())?.RandomSchedule?.DailyCount, Is.EqualTo(4));
    }

    [Test]
    public async Task PendingRuleDoesNotRerandomizeOldDatesBeforeItsEffectiveDate()
    {
        await _tasks.CreateTaskAsync(Definition("未来生效"));
        var task = (await _tasks.GetTaskAsync("未来生效", "DEFAULT"))!;
        var repository = _provider.GetRequiredService<RandomScheduleRepository>();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var tomorrow = today.AddDays(1);
        var before = (await repository.GetOccurrencesAsync(task.ScheduleId!, tomorrow)).Single();
        var selectedDate = today.AddDays(3);
        var definition = Definition(task.Name);
        definition.RandomSchedule = new() { DaysOfWeek = [((int)selectedDate.DayOfWeek + 6) % 7 + 1] };
        await _tasks.UpdateTaskAsync(task.Name, task.Group, new TaskUpdateRequest { Schedule = definition, ExpectedVersion = task.Version });
        var after = (await repository.GetOccurrencesAsync(task.ScheduleId!, tomorrow)).Single();
        var effectiveDate = (await _tasks.GetTaskAsync(task.Name, task.Group))!.EffectiveDate;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.OccurrenceId, Is.EqualTo(before.OccurrenceId));
            Assert.That(after.ScheduledUtc, Is.EqualTo(before.ScheduledUtc));
            Assert.That(effectiveDate, Is.EqualTo(selectedDate));
        }
    }

    private sealed class JobCounter : IJobListener
    {
        public string Name => "验证是否进入执行管线";
        public int Count;
        public ValueTask JobToBeExecuted(IJobExecutionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask JobExecutionVetoed(IJobExecutionContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask JobWasExecuted(IJobExecutionContext context, JobExecutionException? jobException, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return ValueTask.CompletedTask;
        }
    }

    [TestCase(10)]
    [TestCase(90)]
    public async Task LateOccurrenceClosesWhetherQuartzFiresOrDiscards(int lateSeconds)
    {
        await _tasks.CreateTaskAsync(Definition("错过"));
        var task = (await _tasks.GetTaskAsync("错过", "DEFAULT"))!;
        var occurrence = task.RandomOccurrences.Single();
        var planned = DateTimeOffset.UtcNow.AddSeconds(-lateSeconds);
        await using (var pooled = await _provider.GetRequiredService<DatabaseProvider>().GetConnectionAsync())
        {
            using var command = pooled.Connection.CreateCommand();
            command.CommandText = "UPDATE random_schedule_occurrences SET state='Pending',scheduled_utc=@planned,window_end_utc=@end WHERE occurrence_id=@id";
            command.Parameters.AddWithValue("@planned", planned.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@end", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@id", occurrence.OccurrenceId);
            await command.ExecuteNonQueryAsync();
        }
        var counter = new JobCounter();
        _scheduler.ListenerManager.AddJobListener(counter, GroupMatcher<JobKey>.AnyGroup());
        var key = new TriggerKey("late-probe");
        var trigger = TriggerBuilder.Create().WithIdentity(key).ForJob(task.Name, task.Group).StartAt(planned)
            .WithSimpleSchedule(s => s.WithRepeatCount(0).WithMisfireInstruction(SimpleTriggerMisfireInstruction.NextWithRemainingCount))
            .UsingJobData(RandomScheduleCoordinator.SourceKey, "Random").UsingJobData(RandomScheduleCoordinator.InstanceKey, task.TaskInstanceId!)
            .UsingJobData(RandomScheduleCoordinator.ScheduleKey, task.ScheduleId!).UsingJobData(RandomScheduleCoordinator.OccurrenceKey, occurrence.OccurrenceId).Build();
        await _scheduler.ScheduleJob(trigger);
        await _scheduler.Start();
        for (var i = 0; i < 40 && await _scheduler.Exists(key); i++) await Task.Delay(100);
        Assert.That(await _scheduler.Exists(key), Is.False);
        var repository = _provider.GetRequiredService<RandomScheduleRepository>();
        var before = (await repository.GetOccurrencesAsync(task.ScheduleId!, occurrence.BusinessDate)).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(counter.Count, Is.EqualTo(lateSeconds < 60 ? 1 : 0));
            Assert.That(before.State, Is.EqualTo(lateSeconds < 60 ? "Skipped" : "Pending"));
        }
        await repository.ExpireAsync();
        Assert.That((await repository.GetOccurrencesAsync(task.ScheduleId!, occurrence.BusinessDate)).Single().State, Is.EqualTo("Skipped"));
    }
}
