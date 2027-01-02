using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Dashboard;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.UnitTests.Projects;

public sealed class ProjectDashboardTests
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public int Calls { get; private set; }
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default)
        { Calls++; return factory(cancellationToken); }
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Filters_ValidateBeforeCache_AndArchivedProjectSummaryCountsIncludedRows()
    {
        var user = new User(Guid.NewGuid(), false);
        await using var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, user);
        var project = new Project(user.UserId!.Value, "Trip", defaultCurrency: "JPY", defaultExchangeRate: 9m);
        var expense = new Accrual(user.UserId.Value, 10, DateTimeOffset.UtcNow, AccrualType.Expense, exchangeRate: 2);
        expense.AssignProject(project);
        var ignored = new Accrual(user.UserId.Value, 100, DateTimeOffset.UtcNow, AccrualType.Expense, includeInStats: false);
        ignored.AssignProject(project);
        project.Archive();
        ctx.Projects.Add(project);
        ctx.Accruals.AddRange(expense, ignored);
        await new UnitOfWork(ctx).SaveChangesAsync();
        var cache = new Cache();
        var service = new DashboardService(ctx, cache, user);
        await Assert.ThrowsAsync<ValidationException>(() => service.GetMonthlyDynamicsAsync(3, projectId: project.Id, withoutProject: true));
        await Assert.ThrowsAsync<ValidationException>(() => service.GetExpensesByCategoryAsync(null, null, projectId: project.Id, withoutProject: true));
        await Assert.ThrowsAsync<ValidationException>(() => service.GetTopCategoriesAsync(5, null, null, projectId: project.Id, withoutProject: true));
        Assert.Equal(0, cache.Calls);
        var summary = await service.GetProjectSummaryAsync(project.Id);
        Assert.Equal(("Trip", "RUB", 20m, -20m, 1), (summary.Name, summary.Currency, summary.Expense, summary.Balance, summary.AccrualCount));
    }
}
