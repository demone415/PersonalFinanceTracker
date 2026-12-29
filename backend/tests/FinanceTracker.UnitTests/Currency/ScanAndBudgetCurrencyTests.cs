using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Budgets;
using FinanceTracker.Application.Features.Receipts;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Currency;

public class ScanAndBudgetCurrencyTests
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
    private static ReceiptScanService ScanService(AppDbContext db, Mock<IMessagePublisher> publisher)
    {
        var gate = new Mock<IReceiptFeatureGate>();
        gate.SetupGet(x => x.IsScanningEnabled).Returns(true);
        return new(db, new UnitOfWork(db), db.CurrentUser, publisher.Object, gate.Object, NullLogger<ReceiptScanService>.Instance);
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
    public async Task BudgetRejectsNonBaseCurrencyAndOldBudgetHasNoProgress()
    {
        using var db = await ContextAsync("USD");
        var service = new BudgetService(db, new UnitOfWork(db), db.CurrentUser);
        await Assert.ThrowsAsync<ValidationException>(() => service.CreateAsync(new CreateBudgetRequest(CategoryId, 2026, 6, 100m, "RUB")));
        var old = new MonthlyBudget(User, CategoryId, 2026, 6, 100m, "RUB");
        db.MonthlyBudgets.Add(old);
        db.Accruals.Add(new Accrual(User, 100m, new DateTimeOffset(2026, 6, 10, 0, 0, 0, TimeSpan.Zero), AccrualType.Expense, categoryId: CategoryId));
        await new UnitOfWork(db).SaveChangesAsync();
        var progress = Assert.Single(await service.GetProgressAsync(2026, 6));
        Assert.Null(progress.SpentAmount); Assert.Null(progress.RemainingAmount); Assert.Null(progress.Percentage);
        await Assert.ThrowsAsync<ValidationException>(() => service.UpdateAsync(old.Id, new UpdateBudgetRequest(100m, "RUB")));
        await service.UpdateAsync(old.Id, new UpdateBudgetRequest(200m, "USD"));
        var updated = Assert.Single(await service.GetProgressAsync(2026, 6));
        Assert.Equal(100m, updated.SpentAmount); Assert.Equal(100m, updated.RemainingAmount); Assert.Equal(50d, updated.Percentage);
    }
}
