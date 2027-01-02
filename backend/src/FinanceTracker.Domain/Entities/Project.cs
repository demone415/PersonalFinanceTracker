using FinanceTracker.Domain.Common;

namespace FinanceTracker.Domain.Entities;

public class Project : IUserOwnedEntity
{
    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public string Name { get; private set; }
    public string? Description { get; private set; }
    public string? Color { get; private set; }
    public string? Icon { get; private set; }
    public DateTimeOffset? StartDate { get; private set; }
    public DateTimeOffset? EndDate { get; private set; }
    public string? DefaultCurrency { get; private set; }
    public decimal? DefaultExchangeRate { get; private set; }
    public bool IsArchived { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private Project() { Name = string.Empty; }

    public Project(Guid userId, string name, string? description = null, string? color = null,
        string? icon = null, DateTimeOffset? startDate = null, DateTimeOffset? endDate = null,
        string? defaultCurrency = null, decimal? defaultExchangeRate = null)
    {
        Id = Guid.CreateVersion7();
        UserId = userId;
        Name = name;
        Description = description;
        Color = color;
        Icon = icon;
        StartDate = startDate;
        EndDate = endDate;
        DefaultCurrency = defaultCurrency;
        DefaultExchangeRate = defaultExchangeRate;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Update(string name, string? description, string? color, string? icon,
        DateTimeOffset? startDate, DateTimeOffset? endDate, string? defaultCurrency,
        decimal? defaultExchangeRate)
    {
        Name = name;
        Description = description;
        Color = color;
        Icon = icon;
        StartDate = startDate;
        EndDate = endDate;
        DefaultCurrency = defaultCurrency;
        DefaultExchangeRate = defaultExchangeRate;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Archive()
    {
        if (IsArchived) return;
        ArchivedAt = UpdatedAt = DateTimeOffset.UtcNow;
        IsArchived = true;
    }

    public void Restore()
    {
        if (!IsArchived) return;
        IsArchived = false;
        ArchivedAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
