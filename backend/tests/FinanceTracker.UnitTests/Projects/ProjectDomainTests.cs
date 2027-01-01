using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;

namespace FinanceTracker.UnitTests.Projects;

public class ProjectDomainTests
{
    [Fact]
    public void NewProject_IsActive_AndHasServerUtcTimestamps()
    {
        var before = DateTimeOffset.UtcNow;
        var project = new Project(Guid.NewGuid(), "Trip");
        var after = DateTimeOffset.UtcNow;
        Assert.Equal(7, project.Id.Version);
        Assert.False(project.IsArchived);
        Assert.Null(project.ArchivedAt);
        Assert.InRange(project.CreatedAt, before, after);
        Assert.Equal(project.CreatedAt, project.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, project.CreatedAt.Offset);
        Assert.Null(project.DefaultCurrency);
        Assert.Null(project.DefaultExchangeRate);
    }

    [Fact]
    public void ArchiveAndRestore_AreIdempotent_AndTrackArchiveTime()
    {
        var project = new Project(Guid.NewGuid(), "Trip");
        var before = DateTimeOffset.UtcNow;
        project.Archive();
        var archivedAt = Assert.IsType<DateTimeOffset>(project.ArchivedAt);
        Assert.True(project.IsArchived);
        Assert.InRange(archivedAt, before, DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.Zero, archivedAt.Offset);
        project.Archive();
        Assert.Equal(archivedAt, project.ArchivedAt);
        project.Restore();
        Assert.False(project.IsArchived);
        Assert.Null(project.ArchivedAt);
        project.Restore();
        Assert.Null(project.ArchivedAt);
        var beforeAgain = DateTimeOffset.UtcNow;
        project.Archive();
        Assert.True(project.IsArchived);
        Assert.InRange(project.ArchivedAt!.Value, beforeAgain, DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Update_CanChangeAndClearOptionalFields()
    {
        var start = DateTimeOffset.UtcNow;
        var project = new Project(Guid.NewGuid(), "Trip", "description", "#abcdef", "plane", start,
            start.AddDays(3), "JPY", 0.6m);
        project.Update("New name", null, null, null, null, null, null, null);
        Assert.Equal("New name", project.Name);
        Assert.Null(project.Description);
        Assert.Null(project.Color);
        Assert.Null(project.Icon);
        Assert.Null(project.StartDate);
        Assert.Null(project.EndDate);
        Assert.Null(project.DefaultCurrency);
        Assert.Null(project.DefaultExchangeRate);
        Assert.True(project.UpdatedAt >= project.CreatedAt);
    }

    [Fact]
    public void Assignment_AndRemoval_LeaveMoneyAndGroupUntouched()
    {
        var owner = Guid.NewGuid();
        var group = Guid.NewGuid();
        var accrual = new Accrual(owner, 500m, DateTimeOffset.UtcNow, AccrualType.Expense,
            "JPY", groupId: group, exchangeRate: 0.6m);
        var project = new Project(owner, "Trip", defaultCurrency: "USD", defaultExchangeRate: 10m);
        accrual.AssignProject(project);
        Assert.Equal(project.Id, accrual.ProjectId);
        Assert.Equal(project, accrual.Project);
        accrual.RemoveProject();
        Assert.Null(accrual.ProjectId);
        Assert.Null(accrual.Project);
        Assert.Equal(500m, accrual.Amount);
        Assert.Equal("JPY", accrual.Currency);
        Assert.Equal(0.6m, accrual.ExchangeRate);
        Assert.Equal(group, accrual.GroupId);
    }

    [Fact]
    public void Assignment_RejectsDifferentOwnerAndNewArchivedProject()
    {
        var owner = Guid.NewGuid();
        var accrual = new Accrual(owner, 1m, DateTimeOffset.UtcNow, AccrualType.Expense);
        var other = new Project(Guid.NewGuid(), "Other owner");
        Assert.Throws<ArgumentException>(() => accrual.AssignProject(other));
        var archived = new Project(owner, "Archived");
        archived.Archive();
        Assert.Throws<InvalidOperationException>(() => accrual.AssignProject(archived));
        Assert.Null(accrual.ProjectId);
    }

    [Fact]
    public void ExistingArchivedAssignment_CanBeKeptOrRemoved()
    {
        var owner = Guid.NewGuid();
        var accrual = new Accrual(owner, 1m, DateTimeOffset.UtcNow, AccrualType.Expense);
        var project = new Project(owner, "Trip");
        accrual.AssignProject(project);
        project.Archive();
        accrual.AssignProject(project);
        Assert.Equal(project.Id, accrual.ProjectId);
        accrual.RemoveProject();
        Assert.Null(accrual.ProjectId);
    }
}
