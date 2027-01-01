using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ProjectPersistencePostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    [Fact]
    public async Task FiltersOwnership_RejectsCrossOwnerForeignKey_AndPreservesAccrualOnUserDelete()
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var project = new Project(owner, "Trip");
        var foreign = new Project(other, "Foreign");
        var group = Guid.NewGuid();
        var accrual = new Accrual(owner, 100, DateTimeOffset.UtcNow, AccrualType.Expense, groupId: group);
        accrual.AssignProject(project);
        await using (var db = fixture.Context(new User(owner, true)))
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other});");
            db.Projects.AddRange(project, foreign);
            db.Accruals.Add(accrual);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        await using (var db = fixture.Context(new User(owner, false)))
        {
            Assert.Equal(project.Id, (await db.Projects.SingleAsync(p => p.Id == project.Id)).Id);
            Assert.False(await db.Projects.AnyAsync(p => p.Id == foreign.Id));
            Assert.Equal("Trip", (await db.Accruals.Include(a => a.Project).SingleAsync(a => a.Id == accrual.Id)).Project!.Name);
            await Assert.ThrowsAsync<Npgsql.PostgresException>(async () =>
            {
                await db.Database.ExecuteSqlAsync($"UPDATE public.accruals SET \"ProjectId\" = {foreign.Id} WHERE \"Id\" = {accrual.Id}");
            });
        }
        await using (var db = fixture.Context(new User(owner, true)))
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM auth.users WHERE id = {owner}");
            var kept = await db.Accruals.SingleAsync(a => a.Id == accrual.Id);
            Assert.Null(kept.ProjectId);
            Assert.Equal(owner, kept.UserId);
            Assert.Equal(group, kept.GroupId);
            Assert.Equal(100m, kept.Amount);
            Assert.False(await db.Projects.AnyAsync(p => p.Id == project.Id));
        }
    }

    [Fact]
    public async Task ConcurrentProjectEdits_UseXmin()
    {
        var owner = Guid.NewGuid();
        var project = new Project(owner, "Trip");
        await using (var db = fixture.Context(new User(owner, true)))
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner});");
            db.Projects.Add(project);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        await using var first = fixture.Context(new User(owner, false));
        await using var second = fixture.Context(new User(owner, false));
        var firstCopy = await first.Projects.SingleAsync(p => p.Id == project.Id);
        var secondCopy = await second.Projects.SingleAsync(p => p.Id == project.Id);
        firstCopy.Archive();
        await new UnitOfWork(first).SaveChangesAsync();
        secondCopy.Update("Renamed", null, null, null, null, null, null, null);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => new UnitOfWork(second).SaveChangesAsync());
    }
}
