using Microsoft.Extensions.Logging;

namespace FinanceTracker.Application.Common.Interfaces;

internal static class DashboardCacheInvalidation
{
    // The business transaction has already committed. Cache failures (including
    // cancellation) must never turn a successful write into a retryable failure.
    public static async Task InvalidateAfterCommitAsync(
        this IDashboardCache cache, Guid userId, ILogger logger)
    {
        try
        {
            await cache.InvalidateAsync(userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to invalidate dashboard cache for user {UserId} after commit.", userId);
        }
    }
}
