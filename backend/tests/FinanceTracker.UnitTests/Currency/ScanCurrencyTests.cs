using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Receipts;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Caching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Currency;

public class ScanCurrencyTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid CategoryId = Guid.NewGuid();
    private const string Qr = "t=20260610T1200&s=100.00&fn=1234567890123456&i=123&fp=1234567890&n=1";
    private sealed record CurrentUser(Guid? UserId, bool IsAdmin = false) : ICurrentUserService;

    private static async Task<AppDbContext> ContextAsync(string baseCurrency)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new CurrentUser(User));
        db.UserProfiles.Add(new UserProfile(User, currency: baseCurrency));
        db.Categories.Add(Category.CreateSystem(CategoryId, "Food", "food", "#ffffff"));
        await new UnitOfWork(db).SaveChangesAsync();
        return db;
    }
    private static ReceiptScanService ScanService(AppDbContext db, Mock<IMessagePublisher> publisher, IDashboardCache? cache = null)
    {
        var gate = new Mock<IReceiptFeatureGate>();
        gate.SetupGet(x => x.IsScanningEnabled).Returns(true);
        return new(db, new UnitOfWork(db), db.CurrentUser, publisher.Object, gate.Object, cache ?? Mock.Of<IDashboardCache>(), NullLogger<ReceiptScanService>.Instance);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scan_InvalidatesOwnerAfterCommit_AndPublishesEvenIfCacheFails(bool failCache)
    {
        using var db = await ContextAsync("RUB");
        var publisher = new Mock<IMessagePublisher>();
        var cache = new Mock<IDashboardCache>();
        cache.Setup(x => x.InvalidateAsync(User, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Assert.Single(db.Accruals.AsNoTracking());
                return failCache ? Task.FromException(new InvalidOperationException("cache")) : Task.CompletedTask;
            });
        await ScanService(db, publisher, cache.Object).ScanAsync(new ScanQrRequest(Qr));
        cache.Verify(x => x.InvalidateAsync(User, It.IsAny<CancellationToken>()), Times.Once);
        publisher.Verify(x => x.PublishAsync(It.IsAny<ReceiptFetchRequested>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(db.Accruals.AsNoTracking());
    }
    [Fact]
    public async Task Scan_RemovesOnlyOwnersCachedDashboard()
    {
        using var db = await ContextAsync("RUB");
        var services = new ServiceCollection();
        services.AddFusionCache();
        using var provider = services.BuildServiceProvider();
        var cache = new FusionCacheDashboardCache(provider.GetRequiredService<ZiggyCreatures.Caching.Fusion.IFusionCache>());
        var other = Guid.NewGuid();
        await cache.GetOrSetAsync("owner", User, _ => Task.FromResult(1));
        await cache.GetOrSetAsync("other", other, _ => Task.FromResult(2));
        await ScanService(db, new Mock<IMessagePublisher>(), cache).ScanAsync(new ScanQrRequest(Qr));
        Assert.Equal(3, await cache.GetOrSetAsync("owner", User, _ => Task.FromResult(3)));
        Assert.Equal(2, await cache.GetOrSetAsync("other", other, _ => Task.FromResult(4)));
    }
    [Fact]
    public async Task ForeignBase_RequiresRateBeforeAnyWritesOrMessage()
    {
        using var db = await ContextAsync("USD");
        var publisher = new Mock<IMessagePublisher>();
        await Assert.ThrowsAsync<ValidationException>(() => ScanService(db, publisher).ScanAsync(new ScanQrRequest(Qr)));
        Assert.Empty(db.Accruals); Assert.Empty(db.Receipts);
        publisher.Verify(x => x.PublishAsync(It.IsAny<ReceiptFetchRequested>(), It.IsAny<CancellationToken>()), Times.Never);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ForeignBase_RejectsNonPositiveRate(int rate)
    {
        using var db = await ContextAsync("USD");
        var publisher = new Mock<IMessagePublisher>();
        await Assert.ThrowsAsync<ValidationException>(() => ScanService(db, publisher).ScanAsync(new ScanQrRequest(Qr, rate)));
        Assert.Empty(db.Accruals); Assert.Empty(db.Receipts);
        publisher.Verify(x => x.PublishAsync(It.IsAny<ReceiptFetchRequested>(), It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task ForeignBase_StoresRateAndConvertsAmount()
    {
        using var db = await ContextAsync("USD");
        await ScanService(db, new Mock<IMessagePublisher>()).ScanAsync(new ScanQrRequest(Qr, 0.02m));
        var accrual = Assert.Single(db.Accruals);
        Assert.Equal("RUB", accrual.Currency); Assert.Equal(0.02m, accrual.ExchangeRate); Assert.Equal(2m, accrual.AmountInBaseCurrency);
    }
    [Fact]
    public async Task RubBase_DoesNotInventRate()
    {
        using var db = await ContextAsync("RUB");
        await ScanService(db, new Mock<IMessagePublisher>()).ScanAsync(new ScanQrRequest(Qr, 2m));
        var accrual = Assert.Single(db.Accruals);
        Assert.Null(accrual.ExchangeRate);
        Assert.Equal(100m, accrual.AmountInBaseCurrency);
    }

    [Fact]
    public async Task Scan_AssignsProjectWithoutApplyingDefaults()
    {
        using var db = await ContextAsync("RUB");
        var project = new Project(User, "Trip", defaultCurrency: "USD", defaultExchangeRate: 10m);
        db.Projects.Add(project);
        await new UnitOfWork(db).SaveChangesAsync();
        await ScanService(db, new Mock<IMessagePublisher>()).ScanAsync(new ScanQrRequest(Qr, ProjectId: project.Id));
        var accrual = Assert.Single(db.Accruals);
        Assert.Equal(project.Id, accrual.ProjectId);
        Assert.Equal("RUB", accrual.Currency);
        Assert.Null(accrual.ExchangeRate);
    }

    [Fact]
    public async Task Scan_RejectsArchivedOrForeignProject()
    {
        using var db = await ContextAsync("RUB");
        var archived = new Project(User, "Archived");
        archived.Archive();
        var foreign = new Project(Guid.NewGuid(), "Foreign");
        db.Projects.AddRange(archived, foreign);
        await new UnitOfWork(db).SaveChangesAsync();
        var service = ScanService(db, new Mock<IMessagePublisher>());
        await Assert.ThrowsAsync<ValidationException>(() => service.ScanAsync(new ScanQrRequest(Qr, ProjectId: archived.Id)));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ScanAsync(new ScanQrRequest(Qr, ProjectId: foreign.Id)));
        Assert.Empty(db.Accruals);
        Assert.Empty(db.Receipts);
    }

}
