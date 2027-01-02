using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.UnitTests.Projects;

public sealed class AccrualProjectFilterTests
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default) => factory(cancellationToken);
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private static AppDbContext Context(string name, User user) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, user);
    private static AccrualService Service(AppDbContext db) => new(db, new UnitOfWork(db), db.CurrentUser, new Cache(), NullLogger<AccrualService>.Instance);

    [Fact]
    public async Task FiltersCombineBeforeCountingAndPagination()
    {
        var owner = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var project = new Project(owner, "Trip"); var other = new Project(owner, "Other");
        var category = new Category(owner, "Food", "food", "#ffffff");
        var day = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Accrual Make(int days, int amount, AccrualType type, Guid? categoryId, Project? p)
        {
            var a = new Accrual(owner, amount, day.AddDays(days), type, categoryId: categoryId);
            if (p != null) a.AssignProject(p);
            return a;
        }
        var oldest = Make(2, 10, AccrualType.Expense, category.Id, project);
        var rows = new[] { oldest, Make(3, 15, AccrualType.Expense, category.Id, project), Make(4, 15, AccrualType.Expense, category.Id, other),
            Make(5, 15, AccrualType.Income, category.Id, project), Make(6, 25, AccrualType.Expense, category.Id, project),
            Make(7, 15, AccrualType.Expense, null, project), Make(0, 15, AccrualType.Expense, category.Id, project),
            Make(8, 15, AccrualType.Expense, category.Id, project), Make(3, 15, AccrualType.Expense, category.Id, null) };
        project.Archive();
        await using var db = Context(name, new User(owner, false));
        db.Categories.Add(category); db.Projects.AddRange(project, other); db.Accruals.AddRange(rows);
        await new UnitOfWork(db).SaveChangesAsync(); db.ChangeTracker.Clear();
        var filter = new AccrualFilterRequest(Page: 2, PageSize: 1, DateFrom: day.AddDays(1), DateTo: day.AddDays(7),
            CategoryId: category.Id, AmountMin: 10, AmountMax: 20, Type: AccrualType.Expense, ProjectId: project.Id);
        var result = await Service(db).GetPagedAsync(filter);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(oldest.Id, Assert.Single(result.Items).Id);
        var without = await Service(db).GetPagedAsync(filter with { Page = 1, ProjectId = null, WithoutProject = true });
        Assert.Equal(1, without.TotalCount);
        Assert.Null(Assert.Single(without.Items).ProjectId);
        await Assert.ThrowsAsync<ValidationException>(() => Service(db).GetPagedAsync(filter with { WithoutProject = true }));
    }

    [Fact]
    public async Task FilterRespectsOwnerIsolationAndAdminAccess()
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var project = new Project(other, "Foreign");
        var foreign = new Accrual(other, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        foreign.AssignProject(project); project.Archive();
        await using (var seed = Context(name, new User(owner, true)))
        {
            seed.Projects.Add(project); seed.Accruals.Add(foreign); await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using var regular = Context(name, new User(owner, false));
        Assert.Empty((await Service(regular).GetPagedAsync(new(ProjectId: project.Id))).Items);
        await using var admin = Context(name, new User(owner, true));
        Assert.Equal(foreign.Id, Assert.Single((await Service(admin).GetPagedAsync(new(ProjectId: project.Id))).Items).Id);
    }
}
