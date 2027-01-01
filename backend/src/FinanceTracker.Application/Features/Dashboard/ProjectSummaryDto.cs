namespace FinanceTracker.Application.Features.Dashboard;

public sealed record ProjectSummaryDto(string Name, string Currency, decimal Income, decimal Expense, decimal Balance, int AccrualCount);
