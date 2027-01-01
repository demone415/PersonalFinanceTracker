namespace FinanceTracker.Application.Features.Projects;

public interface IProjectFields
{
    string Name { get; }
    string? Description { get; }
    string? Color { get; }
    string? Icon { get; }
    DateTimeOffset? StartDate { get; }
    DateTimeOffset? EndDate { get; }
    string? DefaultCurrency { get; }
    decimal? DefaultExchangeRate { get; }
}

public sealed record ProjectDto(Guid Id, Guid UserId, string Name, string? Description, string? Color,
    string? Icon, DateTimeOffset? StartDate, DateTimeOffset? EndDate, string? DefaultCurrency,
    decimal? DefaultExchangeRate, bool IsArchived, DateTimeOffset? ArchivedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record CreateProjectRequest(string Name, string? Description, string? Color, string? Icon,
    DateTimeOffset? StartDate, DateTimeOffset? EndDate, string? DefaultCurrency,
    decimal? DefaultExchangeRate, Guid? UserId = null) : IProjectFields;

public sealed record UpdateProjectRequest(string Name, string? Description, string? Color, string? Icon,
    DateTimeOffset? StartDate, DateTimeOffset? EndDate, string? DefaultCurrency, decimal? DefaultExchangeRate) : IProjectFields;

public sealed record ProjectFilterRequest(int Page = 1, int PageSize = 20, bool? IsArchived = null);
