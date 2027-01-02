using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Projects;

public sealed class ProjectServiceTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private static AppDbContext Context(string name, User user) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, user);
    private static ProjectService Service(AppDbContext db, IUserExistence users, IDashboardCache cache) =>
        new(db, new UnitOfWork(db), db.CurrentUser, users, cache, NullLogger<ProjectService>.Instance);
    private static CreateProjectRequest Create(Guid? owner = null) => new("Trip", null, null, null, null, null, "jpy", 0.6m, owner);
    private static readonly UpdateProjectRequest Update = new("Updated", null, null, null, null, null, null, null);

    [Fact]
    public async Task Create_AdminCanSelectExistingUser_RegularUserCannot_AndNoProfileIsNeeded()
    {
        await using var db = Context(Guid.NewGuid().ToString(), new User(Other, true));
        var users = new Mock<IUserExistence>();
        users.Setup(x => x.ExistsAsync(Owner, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var cache = Mock.Of<IDashboardCache>();
        var admin = Service(db, users.Object, cache);
        Assert.Equal(Owner, (await admin.CreateAsync(Create(Owner))).UserId);
        Assert.Equal("JPY", (await admin.GetPagedAsync(new())).Items.Single().DefaultCurrency);
        await Assert.ThrowsAsync<NotFoundException>(() => admin.CreateAsync(Create(Guid.NewGuid())));
        Assert.Empty(db.UserProfiles);
        await using var regularDb = Context(Guid.NewGuid().ToString(), new User(Owner, false));
        var regular = Service(regularDb, users.Object, cache);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => regular.CreateAsync(Create(Other)));
        Assert.Equal(Owner, (await regular.CreateAsync(Create())).UserId);
    }

    [Fact]
    public async Task ListAndMutations_AreIsolated_AdminCanEditForeignAndInvalidateOwner()
    {
        var name = Guid.NewGuid().ToString();
        var project = new Project(Owner, "Own", defaultCurrency: "JPY", defaultExchangeRate: 0.6m);
        var other = new Project(Other, "Other");
        await using (var seed = Context(name, new User(Owner, true)))
        {
            seed.Projects.AddRange(project, other);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        var users = Mock.Of<IUserExistence>();
        var cache = new Mock<IDashboardCache>();
        await using (var userDb = Context(name, new User(Other, false)))
        {
            var service = Service(userDb, users, cache.Object);
            Assert.Single((await service.GetPagedAsync(new())).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => service.GetByIdAsync(project.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(project.Id, Update));
            await Assert.ThrowsAsync<NotFoundException>(() => service.ArchiveAsync(project.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => service.RestoreAsync(project.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => service.DeleteAsync(project.Id));
        }
        await using var adminDb = Context(name, new User(Other, true));
        var admin = Service(adminDb, users, cache.Object);
        var updated = await admin.UpdateAsync(project.Id, Update);
        Assert.Null(updated.DefaultCurrency);
        Assert.Null(updated.DefaultExchangeRate);
        cache.Verify(x => x.InvalidateAsync(Owner, It.IsAny<CancellationToken>()), Times.Once);
        var archived = await admin.ArchiveAsync(project.Id);
        Assert.True(archived.IsArchived);
        Assert.Equal(archived.ArchivedAt, (await admin.ArchiveAsync(project.Id)).ArchivedAt);
        Assert.Single((await admin.GetPagedAsync(new(IsArchived: true))).Items);
        Assert.Null((await admin.RestoreAsync(project.Id)).ArchivedAt);
    }

    [Fact]
    public async Task Delete_DetachesAccrualWithoutChangingMoneyOrGroup_AndInvalidatesOwner()
    {
        var name = Guid.NewGuid().ToString();
        var group = Guid.NewGuid();
        var project = new Project(Owner, "Trip");
        var accrual = new Accrual(Owner, 100m, DateTimeOffset.UtcNow, AccrualType.Expense, "JPY", groupId: group, exchangeRate: 0.6m);
        accrual.AssignProject(project);
        await using (var seed = Context(name, new User(Owner, true)))
        {
            seed.Projects.Add(project);
            seed.Accruals.Add(accrual);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        var cache = new Mock<IDashboardCache>();
        await using var db = Context(name, new User(Other, true));
        await Service(db, Mock.Of<IUserExistence>(), cache.Object).DeleteAsync(project.Id);
        var saved = await db.Accruals.SingleAsync();
        Assert.Null(saved.ProjectId);
        Assert.Equal(group, saved.GroupId);
        Assert.Equal(100m, saved.Amount);
        Assert.Equal(0.6m, saved.ExchangeRate);
        Assert.Equal("JPY", saved.Currency);
        Assert.Empty(await db.Projects.ToListAsync());
        cache.Verify(x => x.InvalidateAsync(Owner, It.IsAny<CancellationToken>()), Times.Once);
    }
}
