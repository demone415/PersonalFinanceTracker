using FinanceTracker.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.Infrastructure.Persistence;

public sealed class UserExistence(AppDbContext db) : IUserExistence
{
    public Task<bool> ExistsAsync(Guid userId, CancellationToken cancellationToken = default) =>
        db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM auth.users WHERE id = {userId}) AS \"Value\"")
            .SingleAsync(cancellationToken);
}
