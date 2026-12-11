using System.Security.Cryptography;
using System.Text;

namespace TaskScheduler.Core.Services;

/// <summary>同数据库及 JobKey 的跨进程短写入临界区。</summary>
public sealed class TaskMutationGate(DatabaseProvider database, TimeProvider timeProvider)
{
    public async Task<IAsyncDisposable> EnterAsync(string name, string group, CancellationToken ct = default)
    {
        var databasePath = Path.GetFullPath(database.DatabasePath).Replace('/', '\\').ToUpperInvariant();
        var key = $"{databasePath.Length}:{databasePath}{group.Length}:{group}{name.Length}:{name}";
        var directory = Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, ".locks");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".lck");
        var started = timeProvider.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 or 11)
            {
                if (timeProvider.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException("task_busy：任务正在被另一操作修改，请稍后重试。", ex);
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, ct).ConfigureAwait(false);
            }
        }
    }
}
