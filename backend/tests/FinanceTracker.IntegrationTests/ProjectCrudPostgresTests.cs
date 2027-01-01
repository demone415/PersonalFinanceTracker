using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ProjectCrudPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private static ProjectService Service(AppDbContext db, IDashboardCache cache) =>
        new(db, new UnitOfWork(db), db.CurrentUser, new UserExistence(db), cache, NullLogger<ProjectService>.Instance);

    [Fact]
    public async Task AdminCrud_ValidatesAuthUser_UsesUtc_DeletesAtomicallyAndAuditsDetach()
    {
        var owner = Guid.NewGuid();
        var admin = new User(Guid.NewGuid(), true);
        await using var initial = fixture.Context(admin);
        var connectionString = initial.Database.GetDbConnection().ConnectionString;
        await initial.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner})");
        AppDbContext Context(User user) => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString)
            .AddInterceptors(new ChangeLogInterceptor(user)).Options, user);
        var cache = new Mock<IDashboardCache>();
        Guid projectId;
        var start = new DateTimeOffset(2027, 5, 1, 12, 0, 0, TimeSpan.FromHours(3));
        await using (var db = Context(admin))
        {
            var service = Service(db, cache.Object);
            var request = new CreateProjectRequest("Trip", null, null, null, start, null, "jpy", 0.6m, owner);
            var result = await service.CreateAsync(request);
            projectId = result.Id;
            Assert.Equal(start.ToUniversalTime(), result.StartDate);
            Assert.Empty(await db.UserProfiles.ToListAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(request with { UserId = Guid.NewGuid() }));
            var accrual = new Accrual(owner, 100, DateTimeOffset.UtcNow, AccrualType.Expense, "JPY", exchangeRate: 0.6m);
            accrual.AssignProject(await db.Projects.SingleAsync(p => p.Id == projectId));
            db.Accruals.Add(accrual);
            await new UnitOfWork(db).SaveChangesAsync();
        }
        await using (var db = Context(new User(owner, false)))
        {
            await Service(db, cache.Object).DeleteAsync(projectId);
        }
        await using (var db = Context(admin))
        {
            Assert.False(await db.Projects.AnyAsync(p => p.Id == projectId));
            Assert.Null((await db.Accruals.SingleAsync()).ProjectId);
            var changes = await db.ChangeLogs.OrderBy(c => c.Timestamp).ToListAsync();
            Assert.Contains(changes, c => c.UserId == owner && c.Action == "Update" && c.ValuesBefore!.Contains(projectId.ToString()));
        }
        cache.Verify(c => c.InvalidateAsync(owner, It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public async Task ConcurrentProjectUpdates_RejectStaleWrite()
    {
        var owner = Guid.NewGuid();
        var user = new User(owner, false);
        var project = new Project(owner, "Initial");
        await using (var seed = fixture.Context(user))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner})");
            seed.Projects.Add(project);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using var first = fixture.Context(user);
        await using var second = fixture.Context(user);
        var p1 = await first.Projects.SingleAsync(p => p.Id == project.Id);
        var p2 = await second.Projects.SingleAsync(p => p.Id == project.Id);
        p1.Update("First", null, null, null, null, null, null, null);
        p2.Update("Second", null, null, null, null, null, null, null);
        await new UnitOfWork(first).SaveChangesAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => new UnitOfWork(second).SaveChangesAsync());
    }}
