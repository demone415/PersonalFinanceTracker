using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.UnitTests.Persistence;

public sealed class AccrualCategoryIsolationTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default) => factory(cancellationToken);
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static AppDbContext Context(string name, User user) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, user);
    private static AccrualService Service(AppDbContext db) => new(db, new UnitOfWork(db), db.CurrentUser, new Cache(), NullLogger<AccrualService>.Instance);
    private static CreateAccrualRequest Create(Guid? categoryId) => new(100m, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", categoryId, null, true, null, null, []);
    private static UpdateAccrualRequest Update(Guid? categoryId) => new(200m, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", categoryId, null, true, null, null, []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_OnlyAcceptsOwnOrSystemCategory(bool admin)
    {
        var name = Guid.NewGuid().ToString();
        var own = new Category(Owner, "own", "icon", "#123456");
        var foreign = new Category(Other, "foreign", "icon", "#123456");
        var shared = Category.CreateSystem(Guid.NewGuid(), "shared", "icon", "#123456");
        await using var db = Context(name, new User(Owner, admin));
        db.Categories.AddRange(own, foreign, shared);
        await new UnitOfWork(db).SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db);

        await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(Create(foreign.Id)));
        await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(Create(Guid.NewGuid())));
        Assert.Empty(await db.Accruals.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(own.Id, (await service.CreateAsync(Create(own.Id))).CategoryId);
        Assert.Equal(shared.Id, (await service.CreateAsync(Create(shared.Id))).CategoryId);
        Assert.Null((await service.CreateAsync(Create(null))).CategoryId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_ValidatesAgainstAccrualOwner_IncludingWhenAdminEditsOtherUsersAccrual(bool admin)
    {
        var name = Guid.NewGuid().ToString();
        var own = new Category(Owner, "own", "icon", "#123456");
        var foreign = new Category(Other, "foreign", "icon", "#123456");
        var shared = Category.CreateSystem(Guid.NewGuid(), "shared", "icon", "#123456");
        var accrual = new Accrual(Owner, 100m, DateTimeOffset.UtcNow, AccrualType.Expense);
        await using var seed = Context(name, new User(Owner, true));
        seed.Categories.AddRange(own, foreign, shared);
        seed.Accruals.Add(accrual);
        await new UnitOfWork(seed).SaveChangesAsync();
        await using var db = Context(name, new User(admin ? Other : Owner, admin));
        var service = Service(db);

        await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(accrual.Id, Update(foreign.Id)));
        await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(accrual.Id, Update(Guid.NewGuid())));
        var unchanged = await db.Accruals.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        Assert.Equal(100m, unchanged.Amount);
        Assert.Null(unchanged.CategoryId);
        Assert.Equal(own.Id, (await service.UpdateAsync(accrual.Id, Update(own.Id))).CategoryId);
        Assert.Equal(shared.Id, (await service.UpdateAsync(accrual.Id, Update(shared.Id))).CategoryId);
        Assert.Null((await service.UpdateAsync(accrual.Id, Update(null))).CategoryId);
    }
}
