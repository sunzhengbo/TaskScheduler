using Microsoft.Extensions.Logging;

namespace TaskScheduler.Core.Services;

/// <summary>仅后台调度所有者运行的可停止维护循环。</summary>
public sealed class RandomScheduleMaintenance(RandomScheduleCoordinator coordinator, RandomScheduleRepository repository,
    TimeProvider clock, ILogger<RandomScheduleMaintenance> logger, IIpcSyncService ipc) : IAsyncDisposable
{
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private readonly Lock _sync = new();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await repository.RecoverClaimsAsync(coordinator.OwnerSessionId, ct).ConfigureAwait(false);
        await coordinator.ReconcileAsync(ct).ConfigureAwait(false);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_loop != null) return;
            _cancellation = new CancellationTokenSource();
            _loop = RunAsync(_cancellation.Token);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    TimeZoneInfo.ClearCachedData();
                    var before = repository.ChangeSequence;
                    await coordinator.ReconcileAsync(ct).ConfigureAwait(false);
                    if (repository.ChangeSequence != before)
                        await ipc.NotifyAsync(Models.SyncEventType.TasksChanged, ct: ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "随机调度维护失败，将在下一周期重试"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async Task StopAsync()
    {
        Task? loop;
        lock (_sync) { _cancellation?.Cancel(); loop = _loop; }
        if (loop != null) await loop.ConfigureAwait(false);
        lock (_sync)
        {
            if (_loop != loop) return;
            _cancellation?.Dispose(); _cancellation = null; _loop = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
