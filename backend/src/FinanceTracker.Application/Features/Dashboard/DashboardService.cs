using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Application.Features.Projects;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.Application.Features.Dashboard;

/// <summary>
/// Dashboard aggregates (Story 2.1). All figures are computed in the database
/// with <c>GROUP BY</c> (ARCHITECTURE.md §11.3) and cached per user for 5 minutes
/// via <see cref="IDashboardCache"/>. Data isolation is enforced by the EF Core
/// global query filter; admins see system-wide aggregates. Only accruals with
/// <c>IncludeInStats = true</c> are counted.
/// </summary>
public sealed class DashboardService(
    IApplicationDbContext db,
    IDashboardCache cache,
    ICurrentUserService currentUser)
{
    // Fallback presentation for accruals with no category.
    private const string UncategorizedName = "Без категории";
    private const string UncategorizedColor = "#6B7280";
    private const string UncategorizedIcon = "ellipsis";

    public Task<DashboardSummaryDto> GetSummaryAsync(int? year, int? month, CancellationToken cancellationToken = default, Guid? projectId = null, bool withoutProject = false)
    {
        var (y, m) = Normalize(year, month);
        return CachedAsync($"summary:{y}-{m}", projectId, withoutProject, ct => ComputeSummaryAsync(y, m, projectId, withoutProject, ct), cancellationToken);
    }

    public Task<IReadOnlyList<ExpenseByCategoryDto>> GetExpensesByCategoryAsync(int? year, int? month, CancellationToken cancellationToken = default, Guid? projectId = null, bool withoutProject = false)
    {
        var (y, m) = Normalize(year, month);
        return CachedAsync($"expenses-by-category:{y}-{m}", projectId, withoutProject, ct => ComputeExpensesByCategoryAsync(y, m, projectId, withoutProject, ct), cancellationToken);
    }

    public Task<IReadOnlyList<MonthlyDynamicsPointDto>> GetMonthlyDynamicsAsync(int months, CancellationToken cancellationToken = default, Guid? projectId = null, bool withoutProject = false)
    {
        var count = Math.Clamp(months, 1, 24);
        var now = DateTimeOffset.UtcNow;
        return CachedAsync($"monthly-dynamics:{count}:{now.Year}-{now.Month}", projectId, withoutProject, ct => ComputeMonthlyDynamicsAsync(count, now, projectId, withoutProject, ct), cancellationToken);
    }

    public Task<IReadOnlyList<TopCategoryDto>> GetTopCategoriesAsync(int limit, int? year, int? month, CancellationToken cancellationToken = default, Guid? projectId = null, bool withoutProject = false)
    {
        var take = Math.Clamp(limit, 1, 20);
        var (y, m) = Normalize(year, month);
        return CachedAsync($"top-categories:{take}:{y}-{m}", projectId, withoutProject, async ct =>
        {
            var all = await ComputeExpensesByCategoryAsync(y, m, projectId, withoutProject, ct);
            return (IReadOnlyList<TopCategoryDto>)all.Take(take).Select(e => new TopCategoryDto(e.CategoryId, e.CategoryName, e.Color, e.Icon, e.Amount)).ToList();
        }, cancellationToken);
    }

    public async Task<ProjectSummaryDto> GetProjectSummaryAsync(Guid projectId, CancellationToken ct = default)
    {
        var caller = RequireUser();
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct)
            ?? throw new NotFoundException(nameof(Project), projectId);
        // Profile currency has a separate lifecycle, so read it on every request.
        var currency = await db.UserProfiles.Where(p => p.Id == project.UserId).Select(p => p.Currency).FirstOrDefaultAsync(ct) ?? "RUB";
        var role = currentUser.IsAdmin ? "admin" : "user";
        var totals = await cache.GetOrSetAsync($"dashboard:project-summary:{caller}:{role}:{projectId}", project.UserId,
            token => AggregateAsync(db.Accruals.Where(a => a.ProjectId == projectId && a.UserId == project.UserId && a.IncludeInStats), token), ct);
        return new(project.Name, currency, totals.Income, totals.Expense, totals.Income - totals.Expense, totals.Count);
    }

    private async Task<T> CachedAsync<T>(string key, Guid? projectId, bool withoutProject, Func<CancellationToken, Task<T>> factory, CancellationToken ct)
    {
        var caller = RequireUser();
        ProjectFilter.Validate(projectId, withoutProject);
        var owner = caller;
        if (projectId.HasValue)
            owner = await db.Projects.AsNoTracking().Where(p => p.Id == projectId.Value).Select(p => (Guid?)p.UserId).FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException(nameof(Project), projectId.Value);
        // General admin aggregates span owners whose writes cannot invalidate a caller tag.
        if (currentUser.IsAdmin && !projectId.HasValue)
            return await factory(ct);
        var filter = projectId.HasValue ? $"project:{projectId.Value}" : withoutProject ? "without-project" : "all";
        return await cache.GetOrSetAsync($"dashboard:{key}:{caller}:{(currentUser.IsAdmin ? "admin" : "user")}:{filter}", owner, factory, ct);
    }

    // ── Computation ───────────────────────────────────────────────────────────

    private async Task<DashboardSummaryDto> ComputeSummaryAsync(int year, int month, Guid? projectId, bool withoutProject, CancellationToken ct)
    {
        var from = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddMonths(1);

        var query = ProjectFilter.Apply(db.Accruals, projectId, withoutProject).Where(a => a.IncludeInStats);
        var month_ = await AggregateAsync(query.Where(a => a.Date >= from && a.Date < to), ct);
        var totals = await AggregateAsync(query, ct);

        var monthIncome = month_.Income;
        var monthExpense = month_.Expense;
        var totalBalance = totals.Income - totals.Expense;

        return new DashboardSummaryDto(
            totalBalance, monthIncome, monthExpense, monthIncome - monthExpense, year, month);
    }

    private async Task<IReadOnlyList<ExpenseByCategoryDto>> ComputeExpensesByCategoryAsync(
        int year, int month, Guid? projectId, bool withoutProject, CancellationToken ct)
    {
        var from = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddMonths(1);

        var raw = await ProjectFilter.Apply(db.Accruals, projectId, withoutProject)
            .Where(a => a.IncludeInStats && a.Date >= from && a.Date < to
                && (a.Type == AccrualType.Expense || a.Type == AccrualType.ReturnExpense))
            .GroupBy(a => a.CategoryId)
            .Select(g => new
            {
                CategoryId = g.Key,
                // Converted to base currency (Epic 8); null rate is 1:1.
                Amount = g.Sum(x => (x.Type == AccrualType.ReturnExpense ? -x.Amount : x.Amount) * (x.ExchangeRate ?? 1m)),
            })
            .ToListAsync(ct);

        var spent = raw.Where(r => r.Amount > 0m).ToList();
        if (spent.Count == 0)
            return [];

        var ids = spent.Where(r => r.CategoryId.HasValue).Select(r => r.CategoryId!.Value).ToList();
        var categories = await db.Categories
            .Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Name, c.Color, c.Icon })
            .ToListAsync(ct);
        var byId = categories.ToDictionary(c => c.Id);

        var total = spent.Sum(r => r.Amount);

        return spent
            .OrderByDescending(r => r.Amount)
            .Select(r =>
            {
                var meta = r.CategoryId.HasValue && byId.TryGetValue(r.CategoryId.Value, out var c) ? c : null;
                return new ExpenseByCategoryDto(
                    r.CategoryId,
                    meta?.Name ?? UncategorizedName,
                    meta?.Color ?? UncategorizedColor,
                    meta?.Icon ?? UncategorizedIcon,
                    r.Amount,
                    total > 0m ? (double)Math.Round(r.Amount / total * 100m, 1) : 0d);
            })
            .ToList();
    }

    private async Task<IReadOnlyList<MonthlyDynamicsPointDto>> ComputeMonthlyDynamicsAsync(
        int months, DateTimeOffset now, Guid? projectId, bool withoutProject, CancellationToken ct)
    {
        var firstOfCurrent = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var from = firstOfCurrent.AddMonths(-(months - 1));
        var to = firstOfCurrent.AddMonths(1);

        var raw = await ProjectFilter.Apply(db.Accruals, projectId, withoutProject)
            .Where(a => a.IncludeInStats && a.Date >= from && a.Date < to)
            .GroupBy(a => new { a.Date.Year, a.Date.Month })
            .Select(g => new
            {
                g.Key.Year,
                g.Key.Month,
                // Converted to base currency (Epic 8); null rate is 1:1.
                Income = g.Sum(x => (x.Type == AccrualType.Income ? x.Amount
                    : x.Type == AccrualType.ReturnIncome ? -x.Amount : 0m) * (x.ExchangeRate ?? 1m)),
                Expense = g.Sum(x => (x.Type == AccrualType.Expense ? x.Amount
                    : x.Type == AccrualType.ReturnExpense ? -x.Amount : 0m) * (x.ExchangeRate ?? 1m)),
            })
            .ToListAsync(ct);

        var byMonth = raw.ToDictionary(r => (r.Year, r.Month));

        // Emit every month in the window, zero-filling gaps so the chart is dense.
        var points = new List<MonthlyDynamicsPointDto>(months);
        for (var i = 0; i < months; i++)
        {
            var d = from.AddMonths(i);
            points.Add(byMonth.TryGetValue((d.Year, d.Month), out var r)
                ? new MonthlyDynamicsPointDto(d.Year, d.Month, r.Income, r.Expense)
                : new MonthlyDynamicsPointDto(d.Year, d.Month, 0m, 0m));
        }

        return points;
    }

    private static async Task<AggregateTotals> AggregateAsync(IQueryable<Accrual> query, CancellationToken ct) =>
        await query.GroupBy(_ => 1).Select(g => new AggregateTotals(
            g.Sum(x => (x.Type == AccrualType.Income ? x.Amount : x.Type == AccrualType.ReturnIncome ? -x.Amount : 0m) * (x.ExchangeRate ?? 1m)),
            g.Sum(x => (x.Type == AccrualType.Expense ? x.Amount : x.Type == AccrualType.ReturnExpense ? -x.Amount : 0m) * (x.ExchangeRate ?? 1m)),
            g.Count())).FirstOrDefaultAsync(ct) ?? new AggregateTotals(0m, 0m, 0);

    public sealed record AggregateTotals(decimal Income, decimal Expense, int Count);

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private Guid RequireUser() =>
        currentUser.UserId ?? throw new ForbiddenAccessException("Authentication required.");

    private static (int Year, int Month) Normalize(int? year, int? month)
    {
        var now = DateTimeOffset.UtcNow;
        var y = year ?? now.Year;
        var m = month is >= 1 and <= 12 ? month.Value : now.Month;
        return (y, m);
    }
}
