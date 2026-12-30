using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Infrastructure.BackgroundJobs;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class IdempotencyCleanupPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin = false) : ICurrentUserService;
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Cleanup_IsBoundedAndRemovesOnlyExpiredRecordsAcrossOwners()
    {
        var now = DateTimeOffset.UtcNow;
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await using var services = new ServiceCollection()
            .AddScoped(_ => fixture.Context(new User(owners[0])))
            .BuildServiceProvider();
        await using (var db = fixture.Context(new User(owners[0])))
        {
            for (var i = 0; i < IdempotencyCleanupService.BatchSize + 2; i++)
            {
                var record = new IdempotencyRecord($"expired-{i}", owners[i % 2], "POST", "/test", "hash");
                if (i % 2 == 0) record.Complete(200, "response", null);
                db.IdempotencyRecords.Add(record);
                db.Entry(record).Property(r => r.ExpiresAt).CurrentValue = now.AddSeconds(-1);
            }
            var boundary = new IdempotencyRecord("boundary", owners[1], "POST", "/test", "hash");
            db.IdempotencyRecords.Add(boundary);
            db.Entry(boundary).Property(r => r.ExpiresAt).CurrentValue = now;
            var liveReservation = new IdempotencyRecord("live-pending", owners[0], "POST", "/test", "hash");
            var liveResponse = new IdempotencyRecord("live-complete", owners[1], "POST", "/test", "hash");
            liveResponse.Complete(200, "response", null);
            db.IdempotencyRecords.AddRange(liveReservation, liveResponse);
            db.Entry(liveReservation).Property(r => r.ExpiresAt).CurrentValue = now.AddSeconds(1);
            db.Entry(liveResponse).Property(r => r.ExpiresAt).CurrentValue = now.AddSeconds(1);
            await db.SaveChangesAsync();
        }

        var cleaner = new IdempotencyCleanupService(services.GetRequiredService<IServiceScopeFactory>(),
            new FixedClock(now), NullLogger<IdempotencyCleanupService>.Instance);
        Assert.Equal(IdempotencyCleanupService.BatchSize, await cleaner.CleanupBatchAsync(CancellationToken.None));
        Assert.Equal(3, await cleaner.CleanupBatchAsync(CancellationToken.None));
        Assert.Equal(0, await cleaner.CleanupBatchAsync(CancellationToken.None));
        await using var verify = fixture.Context(new User(owners[0]));
        var remaining = await verify.IdempotencyRecords.OrderBy(r => r.Key).ToListAsync();
        Assert.Equal(new[] { "live-complete", "live-pending" }, remaining.Select(r => r.Key));
        Assert.True(remaining[0].Completed);
        Assert.False(remaining[1].Completed);
    }

    [Fact]
    public async Task HostedService_CleansOnStartupAndStops()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        await using (var db = fixture.Context(new User(owner)))
        {
            var record = new IdempotencyRecord("startup", owner, "POST", "/test", "hash");
            db.IdempotencyRecords.Add(record);
            db.Entry(record).Property(r => r.ExpiresAt).CurrentValue = now.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        await using var services = new ServiceCollection().AddScoped(_ => fixture.Context(new User(owner))).BuildServiceProvider();
        using var cleaner = new IdempotencyCleanupService(services.GetRequiredService<IServiceScopeFactory>(),
            new FixedClock(now), NullLogger<IdempotencyCleanupService>.Instance);
        await cleaner.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                await using var db = fixture.Context(new User(owner));
                if (!await db.IdempotencyRecords.AnyAsync(r => r.Key == "startup", timeout.Token)) break;
                await Task.Delay(50, timeout.Token);
            }
        }
        finally { await cleaner.StopAsync(CancellationToken.None); }
    }
}
