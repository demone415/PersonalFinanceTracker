using Hangfire.Common;
using Hangfire.Server;

namespace FinanceTracker.Infrastructure.BackgroundJobs;

// Hangfire may receive a duplicate if the process dies after enqueue but before
// the dispatch transaction commits. Serialize only jobs for the same task.
internal sealed class TaskExecutionLockAttribute : JobFilterAttribute, IServerFilter
{
    private const string LockKey = "FinanceTracker.TaskExecutionLock";
    public void OnPerforming(PerformingContext context)
    {
        var taskId = (Guid)context.BackgroundJob.Job.Args[0];
        context.Items[LockKey] = context.Connection.AcquireDistributedLock($"finance-task:{taskId:N}", TimeSpan.FromMinutes(30));
    }

    public void OnPerformed(PerformedContext context)
    {
        if (context.Items.TryGetValue(LockKey, out var value)) ((IDisposable)value).Dispose();
    }
}
