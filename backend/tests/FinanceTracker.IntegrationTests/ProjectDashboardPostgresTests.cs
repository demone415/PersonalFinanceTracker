using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Dashboard;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ProjectDashboardPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        private readonly Dictionary<string, (Guid Owner, object Value)> entries = new();
        public async Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default)
        {
            if (entries.TryGetValue(key, out var entry)) return (T)entry.Value;
            var value = await factory(cancellationToken);
            entries[key] = (userId, value!);
            return value;
        }
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            foreach (var key in entries.Where(e => e.Value.Owner == userId).Select(e => e.Key).ToList()) entries.Remove(key);
            return Task.CompletedTask;
        }
    }
    [Fact]
    public async Task ProjectFilters_AndSummary_RespectOwnersConversionsAndInvalidation()
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var cache = new Cache();
        var now = DateTimeOffset.UtcNow;
        var p = new Project(owner, "Travel", defaultCurrency: "JPY", defaultExchangeRate: 999m);
        var q = new Project(owner, "Other");
        var income = new Accrual(owner, 200, now.AddMonths(-1), AccrualType.Income, currency: "USD");
        var expense = new Accrual(owner, 10000, now, AccrualType.Expense, currency: "JPY", exchangeRate: 0.01m);
        var refund = new Accrual(owner, 10, now, AccrualType.ReturnExpense, currency: "EUR", exchangeRate: 2);
        var excluded = new Accrual(owner, 900, now, AccrualType.Expense, includeInStats: false);
        foreach (var a in new[] { income, expense, refund, excluded }) a.AssignProject(p);
        await using (var seed = fixture.Context(new User(admin, true)))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users(id) VALUES ({owner}), ({other}), ({admin})");
            seed.Projects.AddRange(p, q);
            seed.UserProfiles.Add(new UserProfile(owner, currency: "USD"));
            seed.Accruals.AddRange(income, expense, refund, excluded, new Accrual(owner, 7, now, AccrualType.Expense), new Accrual(other, 300, now, AccrualType.Income));
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using (var editProject = fixture.Context(new User(owner, false)))
        {
            var projects = new ProjectService(editProject, new UnitOfWork(editProject), editProject.CurrentUser,
                new UserExistence(editProject), cache, NullLogger<ProjectService>.Instance);
            await projects.UpdateAsync(p.Id, new UpdateProjectRequest("Travel", null, null, null, null, null, "JPY", 0.5m));
        }
        await using (var verify = fixture.Context(new User(owner, false)))
        {
            var saved = await verify.Accruals.Where(a => a.ProjectId == p.Id).ToListAsync();
            Assert.Equal(("USD", (decimal?)null, 200m), (saved.Single(a => a.Id == income.Id).Currency, saved.Single(a => a.Id == income.Id).ExchangeRate, saved.Single(a => a.Id == income.Id).Amount));
            Assert.Equal(("JPY", (decimal?)0.01m, 10000m), (saved.Single(a => a.Id == expense.Id).Currency, saved.Single(a => a.Id == expense.Id).ExchangeRate, saved.Single(a => a.Id == expense.Id).Amount));
            Assert.Equal(("EUR", (decimal?)2m, 10m), (saved.Single(a => a.Id == refund.Id).Currency, saved.Single(a => a.Id == refund.Id).ExchangeRate, saved.Single(a => a.Id == refund.Id).Amount));
        }
        await using var ctx = fixture.Context(new User(owner, false));
        var service = new DashboardService(ctx, cache, ctx.CurrentUser);
        var summary = await service.GetProjectSummaryAsync(p.Id);
        Assert.Equal(("Travel", "USD", 200m, 80m, 120m, 3), (summary.Name, summary.Currency, summary.Income, summary.Expense, summary.Balance, summary.AccrualCount));
        Assert.Equal(120m, (await service.GetSummaryAsync(now.Year, now.Month, projectId: p.Id)).TotalBalance);
        Assert.Equal(80m, Assert.Single(await service.GetExpensesByCategoryAsync(now.Year, now.Month, projectId: p.Id)).Amount);
        Assert.Equal(80m, Assert.Single(await service.GetTopCategoriesAsync(5, now.Year, now.Month, projectId: p.Id)).Amount);
        Assert.Equal(80m, (await service.GetMonthlyDynamicsAsync(2, projectId: p.Id)).Last().Expense);
        Assert.Equal(7m, (await service.GetSummaryAsync(now.Year, now.Month, withoutProject: true)).MonthExpense);
        await Assert.ThrowsAsync<ValidationException>(() => service.GetSummaryAsync(now.Year, now.Month, projectId: p.Id, withoutProject: true));
        await using (var stranger = fixture.Context(new User(other, false)))
        {
            var forbidden = new DashboardService(stranger, cache, stranger.CurrentUser);
            await Assert.ThrowsAsync<NotFoundException>(() => forbidden.GetProjectSummaryAsync(p.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => forbidden.GetSummaryAsync(now.Year, now.Month, projectId: p.Id));
        }
        await using (var edit = fixture.Context(new User(admin, true)))
        {
            var accruals = new AccrualService(edit, new UnitOfWork(edit), edit.CurrentUser, cache, NullLogger<AccrualService>.Instance);
            await accruals.SetProjectAsync(expense.Id, new SetAccrualProjectRequest { ProjectId = q.Id });
        }
        Assert.Equal(-20m, (await service.GetProjectSummaryAsync(p.Id)).Expense);
        Assert.Equal(100m, (await service.GetProjectSummaryAsync(q.Id)).Expense);
        await using var adminContext = fixture.Context(new User(admin, true));
        var adminService = new DashboardService(adminContext, cache, adminContext.CurrentUser);
        Assert.Equal(300m, (await adminService.GetSummaryAsync(now.Year, now.Month)).MonthIncome);
        await using var demoted = fixture.Context(new User(admin, false));
        var demotedService = new DashboardService(demoted, cache, demoted.CurrentUser);
        Assert.Equal(0m, (await demotedService.GetSummaryAsync(now.Year, now.Month)).MonthIncome);
        await Assert.ThrowsAsync<NotFoundException>(() => demotedService.GetProjectSummaryAsync(p.Id));
    }
}
