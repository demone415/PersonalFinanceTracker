using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;

namespace FinanceTracker.UnitTests.Projects;

public sealed class ProjectFilterTests
{
    [Fact]
    public void Validate_RejectsConflictingFilters()
    {
        Assert.Throws<ValidationException>(() => ProjectFilter.Validate(Guid.NewGuid(), true));
        ProjectFilter.Validate(Guid.NewGuid(), false);
        ProjectFilter.Validate(null, true);
        ProjectFilter.Validate(null, false);
    }

    [Fact]
    public void Apply_FiltersByProjectOrAbsence_AndPreservesExistingPredicates()
    {
        var owner = Guid.NewGuid();
        var project = new Project(owner, "Trip");
        var other = new Project(owner, "Other");
        var selected = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var excluded = new Accrual(owner, 20, DateTimeOffset.UtcNow, AccrualType.Income);
        var different = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var unassigned = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        selected.AssignProject(project); excluded.AssignProject(project); different.AssignProject(other);
        project.Archive();
        var query = new[] { selected, excluded, different, unassigned }.AsQueryable()
            .Where(a => a.Type == AccrualType.Expense);

        Assert.Equal(selected.Id, Assert.Single(ProjectFilter.Apply(query, project.Id, false)).Id);
        Assert.Equal(unassigned.Id, Assert.Single(ProjectFilter.Apply(query, null, true)).Id);
        Assert.Equal(3, ProjectFilter.Apply(query, null, false).Count());
        Assert.Empty(ProjectFilter.Apply(query, Guid.NewGuid(), false));
    }
}
