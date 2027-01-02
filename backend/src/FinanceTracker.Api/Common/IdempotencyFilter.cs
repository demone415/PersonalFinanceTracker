using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FinanceTracker.Api.Common;

/// <summary>Reserves a key in the same SaveChanges as the action's first database write.</summary>
public sealed class IdempotencyFilter : IAsyncActionFilter
{
    private static readonly HashSet<string> ModifyingMethods = ["POST", "PUT", "DELETE", "PATCH"];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var request = http.Request;
        var key = request.Headers["Idempotency-Key"].FirstOrDefault();
        var user = http.RequestServices.GetRequiredService<ICurrentUserService>();
        if (!ModifyingMethods.Contains(request.Method) || string.IsNullOrWhiteSpace(key) || user.UserId is null)
        {
            await next();
            return;
        }
        if (key.Length > 256)
        {
            context.Result = new BadRequestObjectResult("Idempotency-Key is too long.");
            return;
        }

        var db = http.RequestServices.GetRequiredService<IApplicationDbContext>();
        var uow = http.RequestServices.GetRequiredService<IUnitOfWork>();
        var userId = user.UserId.Value;
        var method = request.Method;
        var path = (request.PathBase + request.Path).Value ?? string.Empty;
        var fingerprint = await FingerprintAsync(request, user.IsAdmin);
        var now = DateTimeOffset.UtcNow;
        var lookup = db.IdempotencyRecords.AsNoTracking().Where(r =>
            r.Key == key && r.UserId == userId && r.RequestMethod == method && r.RequestPath == path);
        var existing = await lookup.SingleOrDefaultAsync(http.RequestAborted);
        if (existing is not null && existing.ExpiresAt <= now)
        {
            await lookup.Where(r => r.ExpiresAt <= now).ExecuteDeleteAsync(http.RequestAborted);
            existing = null;
        }
        if (existing is not null)
        {
            Replay(context, existing, fingerprint);
            return;
        }

        // A competing insert rolls back the losing action's first SaveChanges.
        // Only replay the winner's response once it has actually been recorded.
        async Task<bool> TryReplayWinnerAsync()
        {
            uow.DiscardChanges();
            var winner = await lookup.SingleOrDefaultAsync(http.RequestAborted);
            if (winner is null) return false;
            Replay(context, winner, fingerprint);
            return true;
        }

        var reservation = new IdempotencyRecord(key, userId, method, path, fingerprint);
        db.IdempotencyRecords.Add(reservation);
        ActionExecutedContext? executed = null;
        try
        {
            executed = await next();
            if (executed.Exception is not null || executed.Canceled)
            {
                if (IsReservationConflict(executed.Exception) && await TryReplayWinnerAsync())
                {
                    executed.ExceptionHandled = true;
                    executed.Result = context.Result;
                }
                return;
            }

            var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
            var status = executed.Result switch
            {
                ObjectResult o => o.StatusCode ?? 200,
                StatusCodeResult s => s.StatusCode,
                _ => 200,
            };
            var body = executed.Result is ObjectResult { Value: not null } obj
                ? JsonSerializer.Serialize(obj.Value, options)
                : string.Empty;
            var location = executed.Result switch
            {
                CreatedAtActionResult created => http.RequestServices.GetRequiredService<IUrlHelperFactory>()
                    .GetUrlHelper(context).Action(new UrlActionContext
                    {
                        Action = created.ActionName,
                        Controller = created.ControllerName,
                        Values = created.RouteValues,
                        Protocol = request.Scheme,
                        Host = request.Host.Value,
                    }),
                CreatedResult created => created.Location,
                AcceptedResult accepted => accepted.Location,
                _ => http.Response.Headers.Location.ToString(),
            };
            reservation.Complete(status, body, location);
            await uow.SaveChangesAsync(http.RequestAborted);
        }
        catch (DbUpdateException ex) when (IsReservationConflict(ex))
        {
            if (!await TryReplayWinnerAsync()) throw;
            if (executed is not null) executed.Result = context.Result;
        }
    }

    private static bool IsReservationConflict(Exception? exception) =>
        exception is DbUpdateException
        {
            InnerException: PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "IX_idempotency_records_Key_UserId_RequestMethod_RequestPath",
            },
        };

    private static async Task<string> FingerprintAsync(HttpRequest request, bool isAdmin)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Keep the reservation key stable across role changes, but never replay a
        // privileged response (or repeat its write) under different privileges.
        // Legacy fingerprints intentionally conflict until their reservation expires.
        hash.AppendData(Encoding.UTF8.GetBytes(isAdmin ? "role:admin\n" : "role:user\n"));
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
            var fields = form.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new { x.Key, Values = x.Value.ToArray() }).ToArray();
            var files = new List<object>();
            foreach (var file in form.Files.OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.FileName, StringComparer.Ordinal))
            {
                await using var stream = file.OpenReadStream();
                var digest = await SHA256.HashDataAsync(stream, request.HttpContext.RequestAborted);
                files.Add(new { file.Name, file.FileName, file.ContentType, Digest = Convert.ToHexString(digest) });
            }
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { Query = request.QueryString.Value, Fields = fields, Files = files }));
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        // JSON defaults to UTF-8. Equivalent client headers must produce the same fingerprint.
        var contentType = request.GetTypedHeaders().ContentType;
        var mediaType = contentType?.MediaType.Value?.ToLowerInvariant();
        var encoding = contentType?.Encoding?.WebName ?? Encoding.UTF8.WebName;
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.QueryString.Value}\n{mediaType}\n{encoding}\n"));
        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
            var buffer = new byte[81920];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, request.HttpContext.RequestAborted)) > 0)
                hash.AppendData(buffer.AsSpan(0, read));
            request.Body.Position = 0;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Replay(ActionExecutingContext context, IdempotencyRecord record, string fingerprint)
    {
        if (record.RequestFingerprint != fingerprint)
        {
            context.Result = new ConflictObjectResult("Idempotency-Key was used with a different request.");
            return;
        }
        if (!record.Completed)
        {
            context.HttpContext.Response.Headers["Idempotency-Status"] = "pending";
            context.Result = new ConflictObjectResult("The original request is still processing or its outcome is unknown.");
            return;
        }
        if (!string.IsNullOrEmpty(record.ResponseLocation))
            context.HttpContext.Response.Headers.Location = record.ResponseLocation;
        context.Result = string.IsNullOrEmpty(record.ResponseBody)
            ? new StatusCodeResult(record.StatusCode)
            : new ContentResult
            {
                Content = record.ResponseBody,
                ContentType = "application/json; charset=utf-8",
                StatusCode = record.StatusCode,
            };
    }
}
