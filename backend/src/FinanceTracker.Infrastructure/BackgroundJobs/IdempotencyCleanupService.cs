using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinanceTracker.Infrastructure.BackgroundJobs;

/// <summary>Removes expired idempotency records independently of request and receipt processing.</summary>
public sealed class IdempotencyCleanupService(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<IdempotencyCleanupService> logger) : BackgroundService
{
    public const int BatchSize = 500;
    private const int MaxBatchesPerRun = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Do not hold up host startup while the first database connection is opened.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var i = 0; i < MaxBatchesPerRun; i++)
                    if (await CleanupBatchAsync(stoppingToken) < BatchSize) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Idempotency cleanup failed; will retry on the next run."); }

            try { await Task.Delay(Interval, clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>Deletes at most one batch that has expired at the start of this operation.</summary>
    public async Task<int> CleanupBatchAsync(CancellationToken cancellationToken)
    {
        var cutoff = clock.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ids = db.IdempotencyRecords.Where(r => r.ExpiresAt <= cutoff)
            .OrderBy(r => r.ExpiresAt).ThenBy(r => r.Id).Select(r => r.Id).Take(BatchSize);
        return await db.IdempotencyRecords
            .Where(r => r.ExpiresAt <= cutoff && ids.Contains(r.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }
}
