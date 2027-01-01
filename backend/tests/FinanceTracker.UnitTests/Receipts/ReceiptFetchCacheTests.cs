using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Receipts;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Caching;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ZiggyCreatures.Caching.Fusion;

namespace FinanceTracker.UnitTests.Receipts;

public class ReceiptFetchCacheTests
{
    private sealed record BackgroundUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public bool IsAdmin => true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchedReceipt_InvalidatesOwnerAndDoesNotRetryWhenCacheFails(bool failCache)
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new BackgroundUser());
        var receipt = Receipt.CreateForQrScan(owner, 100, now, "qr");
        var accrual = new Accrual(owner, 1, now, AccrualType.Expense, description: Accrual.PendingReceiptDescription);
        accrual.SetReceipt(receipt.Id);
        db.Receipts.Add(receipt);
        db.Accruals.Add(accrual);
        await db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddFusionCache();
        using var container = services.BuildServiceProvider();
        var cache = new FusionCacheDashboardCache(container.GetRequiredService<IFusionCache>());
        await cache.GetOrSetAsync("owner", owner, _ => Task.FromResult(1));
        await cache.GetOrSetAsync("other", other, _ => Task.FromResult(2));
        var failingCache = new Mock<IDashboardCache>();
        failingCache.Setup(c => c.InvalidateAsync(owner, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache"));
        var provider = new Mock<IReceiptProvider>();
        provider.Setup(p => p.GetReceiptAsync("qr", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ReceiptFetchResult.Successful(
                new ReceiptData("Org", "Addr", "7700000000", "Cashier", 1, "42",
                    200, TaxationType.Usn, 100, "fn", "fp", []), "{}"));
        var limiter = new Mock<IReceiptRateLimiter>();
        limiter.Setup(l => l.TryAcquireAsync(owner, It.IsAny<CancellationToken>())).ReturnsAsync(RateLimitDecision.Allowed);
        var processor = new ReceiptFetchProcessor(db, new UnitOfWork(db), provider.Object, limiter.Object,
            Mock.Of<IReceiptDeadLetterQueue>(), Mock.Of<IReceiptFeatureGate>(g => g.IsScanningEnabled),
            failCache ? failingCache.Object : cache, TimeProvider.System, NullLogger<ReceiptFetchProcessor>.Instance);
        Assert.Equal(ReceiptFetchProcessingStatus.Completed, (await processor.ProcessAsync(receipt.Id)).Status);
        Assert.Equal(ReceiptFetchProcessingStatus.Skipped, (await processor.ProcessAsync(receipt.Id)).Status);
        Assert.Equal(2m, (await db.Accruals.AsNoTracking().SingleAsync()).Amount);
        provider.Verify(p => p.GetReceiptAsync("qr", It.IsAny<CancellationToken>()), Times.Once);
        if (failCache)
            failingCache.Verify(c => c.InvalidateAsync(owner, It.IsAny<CancellationToken>()), Times.Once);
        else
        {
            Assert.Equal(3, await cache.GetOrSetAsync("owner", owner, _ => Task.FromResult(3)));
            Assert.Equal(2, await cache.GetOrSetAsync("other", other, _ => Task.FromResult(4)));
        }
    }
}
