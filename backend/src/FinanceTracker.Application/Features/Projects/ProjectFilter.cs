using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Domain.Entities;

namespace FinanceTracker.Application.Features.Projects;

public static class ProjectFilter
{
    public static void Validate(Guid? projectId, bool withoutProject)
    {
        if (projectId.HasValue && withoutProject)
            throw new ValidationException("projectId and withoutProject cannot be used together.");
    }

    public static IQueryable<Accrual> Apply(IQueryable<Accrual> query, Guid? projectId, bool withoutProject)
    {
        Validate(projectId, withoutProject);
        if (projectId.HasValue)
            return query.Where(a => a.ProjectId == projectId.Value);
        return withoutProject ? query.Where(a => a.ProjectId == null) : query;
    }
}
