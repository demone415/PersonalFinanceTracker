using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FinanceTracker.Application.Features.Projects;

public sealed class ProjectService(IApplicationDbContext db, IUnitOfWork unitOfWork,
    ICurrentUserService currentUser, IUserExistence users, IDashboardCache cache, ILogger<ProjectService> logger)
{
    public async Task<PagedResult<ProjectDto>> GetPagedAsync(ProjectFilterRequest filter, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var query = db.Projects.AsNoTracking();
        if (filter.IsArchived.HasValue) query = query.Where(p => p.IsArchived == filter.IsArchived.Value);
        var count = await query.CountAsync(ct);
        var page = Math.Max(1, filter.Page);
        var size = Math.Clamp(filter.PageSize, 1, 100);
        var skip = (int)Math.Min((long)(page - 1) * size, int.MaxValue);
        var projects = await query.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .Skip(skip).Take(size).ToListAsync(ct);
        return new(projects.Select(ToDto).ToList(), page, size, count);
    }

    public async Task<ProjectDto> GetByIdAsync(Guid id, CancellationToken ct = default) => ToDto(await LoadAsync(id, ct));

    public async Task<ProjectDto> CreateAsync(CreateProjectRequest request, CancellationToken ct = default)
    {
        var caller = EnsureAuthenticated();
        if (request.UserId.HasValue && !currentUser.IsAdmin)
            throw new ForbiddenAccessException("Only an administrator can choose the project owner.");
        var owner = request.UserId ?? caller;
        if (request.UserId.HasValue && !await users.ExistsAsync(owner, ct))
            throw new NotFoundException("User", owner);
        var project = new Project(owner, request.Name.Trim(), request.Description, request.Color, request.Icon,
            request.StartDate?.ToUniversalTime(), request.EndDate?.ToUniversalTime(), request.DefaultCurrency?.ToUpperInvariant(), request.DefaultExchangeRate);
        db.Projects.Add(project);
        await unitOfWork.SaveChangesAsync(ct);
        return ToDto(project);
    }

    public async Task<ProjectDto> UpdateAsync(Guid id, UpdateProjectRequest request, CancellationToken ct = default)
    {
        var project = await LoadAsync(id, ct);
        project.Update(request.Name.Trim(), request.Description, request.Color, request.Icon,
            request.StartDate?.ToUniversalTime(), request.EndDate?.ToUniversalTime(), request.DefaultCurrency?.ToUpperInvariant(), request.DefaultExchangeRate);
        await unitOfWork.SaveChangesAsync(ct);
        await cache.InvalidateAfterCommitAsync(project.UserId, logger);
        return ToDto(project);
    }

    public async Task<ProjectDto> ArchiveAsync(Guid id, CancellationToken ct = default)
    {
        var project = await LoadAsync(id, ct);
        project.Archive();
        await unitOfWork.SaveChangesAsync(ct);
        return ToDto(project);
    }

    public async Task<ProjectDto> RestoreAsync(Guid id, CancellationToken ct = default)
    {
        var project = await LoadAsync(id, ct);
        project.Restore();
        await unitOfWork.SaveChangesAsync(ct);
        return ToDto(project);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var project = await LoadAsync(id, ct);
        // Tracked changes are saved with the deletion in one transaction and audited.
        var accruals = await db.Accruals.Where(a => a.ProjectId == id && a.UserId == project.UserId).ToListAsync(ct);
        foreach (var accrual in accruals) accrual.RemoveProject();
        db.Projects.Remove(project);
        await unitOfWork.SaveChangesAsync(ct);
        await cache.InvalidateAfterCommitAsync(project.UserId, logger);
    }

    private Guid EnsureAuthenticated() => currentUser.UserId
        ?? throw new ForbiddenAccessException("Authentication required.");

    private async Task<Project> LoadAsync(Guid id, CancellationToken ct)
    {
        EnsureAuthenticated();
        var query = db.Projects.AsQueryable();
        return await query.FirstOrDefaultAsync(p => p.Id == id, ct)
            ?? throw new NotFoundException(nameof(Project), id);
    }

    private static ProjectDto ToDto(Project p) => new(p.Id, p.UserId, p.Name, p.Description, p.Color, p.Icon,
        p.StartDate, p.EndDate, p.DefaultCurrency, p.DefaultExchangeRate, p.IsArchived, p.ArchivedAt, p.CreatedAt, p.UpdatedAt);
}
