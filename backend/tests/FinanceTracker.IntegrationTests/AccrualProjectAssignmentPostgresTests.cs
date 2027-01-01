using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class AccrualProjectAssignmentPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default) => factory(cancellationToken);
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private static AccrualService Service(AppDbContext db) => new(db, new UnitOfWork(db), db.CurrentUser, new Cache(), NullLogger<AccrualService>.Instance);

    [Fact]
    public async Task BulkAssignment_IsAtomicAndRespectsOwnersAndArchive()
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid();
        var project = new Project(owner, "Trip"); var foreignProject = new Project(other, "Other");
        var a = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var b = new Accrual(owner, 20, DateTimeOffset.UtcNow, AccrualType.Income);
        var foreign = new Accrual(other, 30, DateTimeOffset.UtcNow, AccrualType.Expense);
        await using (var seed = fixture.Context(new User(owner, true)))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other});");
            seed.Projects.AddRange(project, foreignProject); seed.Accruals.AddRange(a, b, foreign);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using (var db = fixture.Context(new User(other, true)))
        {
            var service = Service(db);
            await Assert.ThrowsAsync<NotFoundException>(() => service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, foreign.Id], ProjectId = project.Id }));
            Assert.All(await db.Accruals.AsNoTracking().Where(x => x.Id == a.Id || x.Id == foreign.Id).ToListAsync(), x => Assert.Null(x.ProjectId));
            await service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, b.Id], ProjectId = project.Id });
        }
        await using (var db = fixture.Context(new User(owner, false)))
        {
            var service = Service(db);
            var list = await service.GetPagedAsync(new());
            Assert.Equal(2, list.Items.Count(x => x.ProjectId == project.Id && x.ProjectName == "Trip"));
            var trackedProject = await db.Projects.SingleAsync(x => x.Id == project.Id);
            trackedProject.Archive(); await new UnitOfWork(db).SaveChangesAsync();
            await service.SetProjectAsync(a.Id, new SetAccrualProjectRequest { ProjectId = project.Id });
            await service.SetProjectAsync(a.Id, new SetAccrualProjectRequest { ProjectId = null });
            await Assert.ThrowsAsync<ValidationException>(() => service.SetProjectAsync(a.Id, new SetAccrualProjectRequest { ProjectId = project.Id }));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleProjectRead_FailsWhenProjectArchivedOrDeletedBeforeAssignment(bool delete)
    {
        var owner = Guid.NewGuid(); var project = new Project(owner, "Trip");
        var accrual = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        await using (var seed = fixture.Context(new User(owner, false)))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner});");
            seed.Projects.Add(project); seed.Accruals.Add(accrual);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using var assignDb = fixture.Context(new User(owner, false));
        var staleProject = await assignDb.Projects.SingleAsync(p => p.Id == project.Id);
        var target = await assignDb.Accruals.SingleAsync(a => a.Id == accrual.Id);
        await using (var otherDb = fixture.Context(new User(owner, false)))
        {
            var current = await otherDb.Projects.SingleAsync(p => p.Id == project.Id);
            if (delete) otherDb.Projects.Remove(current); else current.Archive();
            await new UnitOfWork(otherDb).SaveChangesAsync();
        }
        target.AssignProject(staleProject);
        await Assert.ThrowsAsync<ConflictException>(() => new UnitOfWork(assignDb).SaveChangesAsync());
        await using var verify = fixture.Context(new User(owner, false));
        Assert.Null((await verify.Accruals.AsNoTracking().SingleAsync(a => a.Id == accrual.Id)).ProjectId);
    }
}
