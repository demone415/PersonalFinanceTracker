using System.Text.Json;
using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinanceTracker.UnitTests.Persistence;

public sealed class AccrualProjectAssignmentTests
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public List<Guid> Invalidated { get; } = [];
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default) => factory(cancellationToken);
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) { Invalidated.Add(userId); return Task.CompletedTask; }
    }
    private static AppDbContext Context(string name, User user) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, user);
    private static AccrualService Service(AppDbContext db, Cache cache) => new(db, new UnitOfWork(db), db.CurrentUser, cache, NullLogger<AccrualService>.Instance);
    private static UpdateAccrualRequest Update() => new(200m, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", null, null, false, null, null, []);

    [Fact]
    public async Task Update_DistinguishesAbsentAndNull_AndPreservesArchivedAssignment()
    {
        var owner = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var project = new Project(owner, "Trip"); var accrual = new Accrual(owner, 100, DateTimeOffset.UtcNow, AccrualType.Expense);
        accrual.AssignProject(project); project.Archive();
        await using var db = Context(name, new User(owner, false));
        db.Projects.Add(project); db.Accruals.Add(accrual); await new UnitOfWork(db).SaveChangesAsync(); db.ChangeTracker.Clear();
        var service = Service(db, new Cache());
        Assert.Equal(project.Id, (await service.UpdateAsync(accrual.Id, Update())).ProjectId);
        Assert.Equal(project.Id, (await service.UpdateAsync(accrual.Id, Update() with { ProjectId = project.Id })).ProjectId);
        Assert.Null((await service.UpdateAsync(accrual.Id, Update() with { ProjectId = null })).ProjectId);
        await Assert.ThrowsAsync<ValidationException>(() => service.UpdateAsync(accrual.Id, Update() with { ProjectId = project.Id }));
    }

    [Fact]
    public async Task Bulk_ValidatesEveryOwnerBeforeMutation_AndInvalidatesEachOwner()
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var p = new Project(owner, "Trip");
        var a = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var b = new Accrual(other, 20, DateTimeOffset.UtcNow, AccrualType.Income);
        await using var db = Context(name, new User(owner, true));
        db.Projects.Add(p); db.Accruals.AddRange(a, b); await new UnitOfWork(db).SaveChangesAsync(); db.ChangeTracker.Clear();
        var cache = new Cache(); var service = Service(db, cache);
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, b.Id], ProjectId = p.Id }));
        Assert.All(await db.Accruals.AsNoTracking().ToListAsync(), x => Assert.Null(x.ProjectId));
        await service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, b.Id], ProjectId = null });
        Assert.Contains(owner, cache.Invalidated); Assert.Contains(other, cache.Invalidated);
    }

    [Fact]
    public void SpecialRequests_RequireProjectIdEvenForDetach()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SetAccrualProjectRequest>("{}"));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BulkAccrualProjectRequest>("{\"accrualIds\":[]}", new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var explicitNull = JsonSerializer.Deserialize<SetAccrualProjectRequest>("{\"projectId\":null}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(explicitNull.ProjectId);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var omittedUpdate = JsonSerializer.Deserialize<UpdateAccrualRequest>("{}", options)!;
        var nullUpdate = JsonSerializer.Deserialize<UpdateAccrualRequest>("{\"projectId\":null}", options)!;
        Assert.False(omittedUpdate.HasProjectId);
        Assert.True(nullUpdate.HasProjectId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAndSingleAssignment_RespectOwnerAndShowProject(bool admin)
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var own = new Project(owner, "Trip"); var foreign = new Project(other, "Foreign");
        var grouped = Guid.NewGuid();
        await using var seed = Context(name, new User(owner, true));
        seed.Projects.AddRange(own, foreign); await new UnitOfWork(seed).SaveChangesAsync();
        await using var db = Context(name, new User(owner, admin));
        var service = Service(db, new Cache());
        var create = new CreateAccrualRequest(12, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", null, null, false, grouped, null, []);
        await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(create with { ProjectId = foreign.Id }));
        var created = await service.CreateAsync(create with { ProjectId = own.Id });
        Assert.Equal(own.Id, created.ProjectId); Assert.Equal("Trip", created.ProjectName);
        Assert.Equal("Trip", Assert.Single((await service.GetPagedAsync(new())).Items).ProjectName);
        await service.SetProjectAsync(created.Id, new SetAccrualProjectRequest { ProjectId = null });
        var detached = await service.GetByIdAsync(created.Id);
        Assert.Null(detached.ProjectId); Assert.Equal(grouped, detached.GroupId); Assert.False(detached.IncludeInStats);
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetProjectAsync(created.Id, new SetAccrualProjectRequest { ProjectId = foreign.Id }));
    }

    [Fact]
    public async Task BulkMissingOrInaccessibleId_DoesNotMutateAnything()
    {
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var name = Guid.NewGuid().ToString();
        var project = new Project(owner, "Trip");
        var a = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var b = new Accrual(other, 20, DateTimeOffset.UtcNow, AccrualType.Expense);
        await using var seed = Context(name, new User(owner, true));
        seed.Projects.Add(project); seed.Accruals.AddRange(a, b); await new UnitOfWork(seed).SaveChangesAsync();
        await using var db = Context(name, new User(owner, false)); var service = Service(db, new Cache());
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, b.Id], ProjectId = project.Id }));
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetProjectsAsync(new BulkAccrualProjectRequest { AccrualIds = [a.Id, Guid.NewGuid()], ProjectId = project.Id }));
        Assert.Null((await db.Accruals.AsNoTracking().SingleAsync()).ProjectId);
    }
}
