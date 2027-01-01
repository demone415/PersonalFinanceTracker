using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Categories;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class CategoryAuditPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    [Fact]
    public async Task DeleteSystemCategory_RecordsEachCascadedBudgetUnderItsOwner()
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var admin = new User(Guid.NewGuid(), true);
        var category = Category.CreateSystem(Guid.NewGuid(), "shared", "icon", "#123456");
        var one = new MonthlyBudget(owner, category.Id, 2026, 1, 10m);
        var two = new MonthlyBudget(other, category.Id, 2026, 1, 20m);
        await using var initial = fixture.Context(admin);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(initial.Database.GetConnectionString())
            .AddInterceptors(new ChangeLogInterceptor(admin)).Options;
        await initial.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other});");
        initial.Categories.Add(category); initial.MonthlyBudgets.AddRange(one, two);
        await initial.SaveChangesAsync();
        await using (var db = new AppDbContext(options, admin))
            await new CategoryService(db, new UnitOfWork(db), admin).DeleteAsync(category.Id);
        await using var verify = new AppDbContext(options, admin);
        Assert.Empty(await verify.MonthlyBudgets.IgnoreQueryFilters().Where(b => b.CategoryId == category.Id).ToListAsync());
        var logs = await verify.ChangeLogs.IgnoreQueryFilters().Where(l => l.EntityType == "MonthlyBudget" && l.Action == "Delete").ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.Contains(logs, l => l.EntityId == one.Id && l.UserId == owner);
        Assert.Contains(logs, l => l.EntityId == two.Id && l.UserId == other);
    }
}
