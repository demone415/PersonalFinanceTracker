using System.Text.Json;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace FinanceTracker.Application.Features.Export;

/// <summary>
/// Producer side of the async CSV export (T6.2.1): persists a Pending
/// <see cref="BackgroundTask"/> for the caller with a durable dispatch payload,
/// returning the job id to poll. The heavy lifting (querying + CSV + upload)
/// happens off-request in <see cref="AccrualExportProcessor"/> — the request
/// never exports inline (ARCHITECTURE.md §async import/export).
/// </summary>
public sealed class AccrualExportService(
    IApplicationDbContext db,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUser,
    ILogger<AccrualExportService> logger)
{
    public async Task<ExportJobResponse> CreateExportAsync(
        AccrualExportFilter filter,
        CancellationToken cancellationToken = default)
    {
        var userId = currentUser.UserId
            ?? throw new ForbiddenAccessException("Authentication required.");

        ProjectFilter.Validate(filter.ProjectId, filter.WithoutProject);
        var task = new BackgroundTask(userId, BackgroundTaskType.ExportCsv);
        task.SetDispatchPayload(JsonSerializer.Serialize(filter));
        db.BackgroundTasks.Add(task);

        // Persist the task and dispatch payload atomically.
        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Accepted CSV export job {JobId} for user {UserId}.", task.Id, userId);

        return new ExportJobResponse(task.Id);
    }
}
