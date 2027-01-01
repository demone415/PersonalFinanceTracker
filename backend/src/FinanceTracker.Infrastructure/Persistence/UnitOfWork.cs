using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FinanceTracker.Infrastructure.Persistence;

/// <summary>
/// Default <see cref="IUnitOfWork"/> backed by <see cref="AppDbContext"/>.
/// Registered per request (scoped) so it shares the request's change tracker.
/// </summary>
public sealed class UnitOfWork(AppDbContext dbContext) : IUnitOfWork
{
    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg &&
            ((pg.SqlState == PostgresErrorCodes.CheckViolation && pg.ConstraintName == "CK_accruals_project_active") ||
             (pg.SqlState == PostgresErrorCodes.ForeignKeyViolation && pg.ConstraintName == "FK_accruals_projects_UserId_ProjectId")))
        {
            throw new ConflictException("The project is archived, unavailable, or belongs to another user.");
        }
    }

    public void DiscardChanges()
        => dbContext.ChangeTracker.Clear();
}
