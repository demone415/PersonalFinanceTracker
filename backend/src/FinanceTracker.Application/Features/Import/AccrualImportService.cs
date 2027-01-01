using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace FinanceTracker.Application.Features.Import;

/// <summary>
/// Producer side of the async FNS import (Story 6.1): stores the uploaded .xlsx in
/// the private bucket, persists a Pending <see cref="BackgroundTask"/> for the
/// caller with a durable dispatch payload, returning the job id to poll. Parsing,
/// dedup and persistence happen off-request in <see cref="AccrualImportProcessor"/>
/// — the request never imports inline (ARCHITECTURE.md §async import/export).
/// </summary>
public sealed class AccrualImportService(
    IApplicationDbContext db,
    IUnitOfWork unitOfWork,
    ICurrentUserService currentUser,
    IFileStorage fileStorage,
    ILogger<AccrualImportService> logger)
{
    private const string XlsxContentType =
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public async Task<ImportJobResponse> CreateImportAsync(
        Stream file,
        CancellationToken cancellationToken = default, Guid? projectId = null)
    {
        var userId = currentUser.UserId
            ?? throw new ForbiddenAccessException("Authentication required.");

        if (file is null || (file.CanSeek && file.Length == 0))
            throw new ValidationException("Файл импорта пуст.");

        if (projectId is { } id)
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, cancellationToken)
                ?? throw new NotFoundException(nameof(Project), id);
            if (project.IsArchived) throw new ValidationException("Cannot assign an archived project.");
        }
        var task = new BackgroundTask(userId, BackgroundTaskType.ImportFns);

        // Store the source workbook under a private, randomly generated key the job reads
        // off-request. It is never exposed to the client (no presigned URL).
        var sourceObjectKey = $"imports/src/{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()}.xlsx";
        await fileStorage.UploadAsync(sourceObjectKey, file, XlsxContentType, cancellationToken);

        task.SetDispatchPayload(projectId.HasValue ? JsonSerializer.Serialize(new ImportDispatchPayload(sourceObjectKey, projectId.Value)) : sourceObjectKey);
        db.BackgroundTasks.Add(task);

        // Persist the task and dispatch payload atomically.
        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Accepted FNS import job {JobId} for user {UserId}.", task.Id, userId);

        return new ImportJobResponse(task.Id);
    }
}
