namespace FinanceTracker.Application.Common.Interfaces;

public interface IUserExistence
{
    Task<bool> ExistsAsync(Guid userId, CancellationToken cancellationToken = default);
}
