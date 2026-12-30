using System.Text.Json;
using FinanceTracker.Application.Features.Export;
using FinanceTracker.Application.Features.Import;
using FinanceTracker.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FinanceTracker.Infrastructure.BackgroundJobs;

// The task and its dispatch payload share a single commit. A row lock serializes
// dispatchers across instances; a rolled-back transaction makes it eligible again.
internal sealed class DurableJobDispatcher(
    IConfiguration configuration,
    IServiceScopeFactory scopes,
    ILogger<DurableJobDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await DispatchOneAsync(stoppingToken)) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Background job dispatch failed; will retry."); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task<bool> DispatchOneAsync(CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("Postgres"));
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var select = new NpgsqlCommand("""
            SELECT "Id", "Type", "DispatchPayload" FROM public.background_tasks
            WHERE "DispatchPayload" IS NOT NULL
            ORDER BY "CreatedAt" FOR UPDATE SKIP LOCKED LIMIT 1
            """, connection, transaction);
        Guid id;
        BackgroundTaskType type;
        string payload;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            id = reader.GetGuid(0);
            type = (BackgroundTaskType)reader.GetInt32(1);
            payload = reader.GetString(2);
        }

        AccrualExportFilter? filter = null;
        try
        {
            if (type == BackgroundTaskType.ExportCsv)
                filter = JsonSerializer.Deserialize<AccrualExportFilter>(payload)
                    ?? throw new JsonException("Missing filter.");
            else if (type != BackgroundTaskType.ImportFns || string.IsNullOrWhiteSpace(payload))
                throw new JsonException("Invalid task type or source.");
        }
        catch (JsonException)
        {
            // A corrupt row must not permanently block every later task.
            await using var failed = new NpgsqlCommand("""
                UPDATE public.background_tasks SET "DispatchPayload" = NULL, "Status" = @failed,
                    "Error" = 'Не удалось поставить задачу в очередь.', "CompletedAt" = now()
                WHERE "Id" = @id
                """, connection, transaction);
            failed.Parameters.AddWithValue("id", id);
            failed.Parameters.AddWithValue("failed", (int)BackgroundTaskStatus.Failed);
            await failed.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            logger.LogError("Invalid dispatch payload for background task {TaskId}.", id);
            return true;
        }

        using var scope = scopes.CreateScope();
        if (type == BackgroundTaskType.ExportCsv)
            scope.ServiceProvider.GetRequiredService<IAccrualExportScheduler>().Enqueue(id, filter!);
        else
            scope.ServiceProvider.GetRequiredService<IAccrualImportScheduler>().Enqueue(id, payload);
        await using var update = new NpgsqlCommand(
            "UPDATE public.background_tasks SET \"DispatchPayload\" = NULL WHERE \"Id\" = @id", connection, transaction);
        update.Parameters.AddWithValue("id", id);
        await update.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
