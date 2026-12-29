using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class AccrualDeletionPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    private AppDbContext Context(User user) => fixture.Context(user);

    private static AccrualService Service(AppDbContext db, User user, IDashboardCache cache) =>
        new(db, new UnitOfWork(db), user, cache, NullLogger<AccrualService>.Instance);

    [Fact]
    public async Task Delete_RemovesOwnedReceiptAndItems_WithoutXminConflict_AndKeepsOtherData()
    {
        var date = DateTimeOffset.UtcNow;
        var receipt = Receipt.CreateImported(owner, "39", 100, date, inn: "1234567890");
        receipt.AddItem(new ReceiptItem(receipt.Id, "item", 1m, 1m, 1m));
        var accrual = new Accrual(owner, 1m, date, AccrualType.Expense);
        accrual.SetReceipt(receipt.Id);
        var foreign = Receipt.CreateManual(other, 100, date);
        var badLink = new Accrual(owner, 1m, date, AccrualType.Expense);
        badLink.SetReceipt(foreign.Id);
        await using (var db = Context(new User(null, true)))
        {
            db.Receipts.AddRange(receipt, foreign);
            db.Accruals.AddRange(accrual, badLink);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        var admin = new User(other, true);
        var cache = new Mock<IDashboardCache>();
        await using (var db = Context(admin))
        {
            await Service(db, admin, cache.Object).DeleteAsync(accrual.Id);
            await Service(db, admin, cache.Object).DeleteAsync(badLink.Id);
        }
        await using (var db = Context(admin))
        {
            Assert.False(await db.Accruals.AnyAsync(a => a.Id == accrual.Id || a.Id == badLink.Id));
            Assert.False(await db.Receipts.AnyAsync(r => r.Id == receipt.Id));
            Assert.False(await db.ReceiptItems.AnyAsync(i => i.ReceiptId == receipt.Id));
            Assert.True(await db.Receipts.AnyAsync(r => r.Id == foreign.Id));
            // The partial unique index permits importing the same fiscal key again.
            db.Receipts.Add(Receipt.CreateImported(owner, "39", 100, date, inn: "1234567890"));
            await new UnitOfWork(db).SaveChangesAsync();
        }
        cache.Verify(c => c.InvalidateAsync(owner, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task AdminCreatingManualReceipt_UsesAccrualOwner()
    {
        var accrual = new Accrual(owner, 1m, DateTimeOffset.UtcNow, AccrualType.Expense);
        var admin = new User(other, true);
        await using var db = Context(admin);
        db.Accruals.Add(accrual);
        await new UnitOfWork(db).SaveChangesAsync();
        var dto = await Service(db, admin, Mock.Of<IDashboardCache>()).GetOrCreateReceiptAsync(accrual.Id);
        Assert.Equal(owner, (await db.Receipts.SingleAsync(r => r.Id == dto.Id)).UserId);
    }
}
