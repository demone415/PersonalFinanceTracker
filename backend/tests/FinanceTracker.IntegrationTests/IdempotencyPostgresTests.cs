using FinanceTracker.Api.Common;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class IdempotencyPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private readonly Guid UserId = Guid.NewGuid();
    private sealed record User(Guid? UserId, bool IsAdmin = false) : ICurrentUserService;
    private AppDbContext NewDb() => fixture.Context(new User(UserId));

    private async Task<IActionResult?> Run(string method, string payload,
        Func<AppDbContext, Task<IActionResult>> action, Action<HttpContext>? observe = null,
        string? contentType = null)
    {
        await using var db = NewDb();
        var services = new ServiceCollection().AddLogging().AddOptions()
            .Configure<JsonOptions>(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()))
            .AddSingleton<IApplicationDbContext>(db)
            .AddSingleton<ICurrentUserService>(db.CurrentUser)
            .AddSingleton<IUnitOfWork>(new UnitOfWork(db))
            .BuildServiceProvider();
        await using (services)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Method = method;
            http.Request.ContentType = contentType;
            http.Request.Path = "/api/v1/accruals/test";
            http.Request.Headers["Idempotency-Key"] = "test-key";
            http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
            var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
            var executing = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?> { ["payload"] = payload }, new object());
            var filter = new IdempotencyFilter();
            var executed = new ActionExecutedContext(actionContext, [], new object());
            await filter.OnActionExecutionAsync(executing, async () =>
            {
                // MVC passes action exceptions back to the filter through the executed context.
                try { executed.Result = await action(db); }
                catch (Exception ex) { executed.Exception = ex; }
                return executed;
            });
            if (!executed.ExceptionHandled && executed.Exception is { } error) throw error;
            observe?.Invoke(http);
            return executed.Result ?? executing.Result;
        }
    }

    [Fact]
    public async Task JsonWithExplicitUtf8_ReplaysWhenCharsetIsOmitted()
    {
        await Run("POST", "{}", _ => Task.FromResult<IActionResult>(new OkObjectResult(new { id = 1 })),
            contentType: "application/json; charset=utf-8");
        var result = await Run("POST", "{}", _ => throw new InvalidOperationException("must not execute"),
            contentType: "application/json");
        Assert.IsType<ContentResult>(result);
    }

    [Fact]
    public async Task DifferentMethodAndPayload_AreNotReplayed()
    {
        var count = 0;
        Task<IActionResult> Action(AppDbContext db) { count++; return Task.FromResult<IActionResult>(new OkObjectResult(new { value = count })); }
        await Run("PUT", "first", Action);
        var mismatch = await Run("PUT", "different", Action);
        await Run("DELETE", "first", Action);
        Assert.Equal(2, count);
        Assert.IsType<ConflictObjectResult>(mismatch);
    }

    [Fact]
    public async Task ConcurrentRequests_OnlyOneAccrualIsCommitted()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Run("POST", "same", async db => {
            db.Accruals.Add(new Accrual(UserId, 10, DateTimeOffset.UtcNow, AccrualType.Expense));
            await new UnitOfWork(db).SaveChangesAsync();
            ready.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return new OkObjectResult(new { type = AccrualType.Expense });
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var duplicate = await Run("POST", "same", async db => {
            db.Accruals.Add(new Accrual(UserId, 10, DateTimeOffset.UtcNow, AccrualType.Expense));
            await new UnitOfWork(db).SaveChangesAsync();
            return new OkResult();
        });
        release.SetResult();
        await first;
        Assert.IsType<ConflictObjectResult>(duplicate);
        await using var verify = NewDb();
        Assert.Equal(1, await verify.Accruals.CountAsync());
    }

    [Fact]
    public async Task CompletedResponse_ReplaysStatusLocationAndStringEnum()
    {
        var calls = 0;
        Task<IActionResult> Action(AppDbContext db)
        {
            calls++;
            return Task.FromResult<IActionResult>(new CreatedResult("/resource/42", new { type = AccrualType.Expense }));
        }
        await Run("POST", "same", Action);
        string? location = null;
        var replay = Assert.IsType<ContentResult>(await Run("POST", "same", Action, http => location = http.Response.Headers.Location));
        Assert.Equal(1, calls);
        Assert.Equal(201, replay.StatusCode);
        Assert.Equal("/resource/42", location);
        Assert.Contains("\"Expense\"", replay.Content);
    }

    [Fact]
    public async Task Delete_ReplaysNoContentUntilExpiry()
    {
        var calls = 0;
        Task<IActionResult> Delete(AppDbContext db)
        {
            calls++;
            return Task.FromResult<IActionResult>(new NoContentResult());
        }
        await Run("DELETE", "", Delete);
        var replay = Assert.IsType<StatusCodeResult>(await Run("DELETE", "", Delete));
        Assert.Equal(204, replay.StatusCode);
        Assert.Equal(1, calls);
        await using var db = NewDb();
        var expired = DateTimeOffset.UtcNow.AddMinutes(-1);
        var records = db.IdempotencyRecords.Where(r => r.UserId == UserId);
        await records.ExecuteUpdateAsync(s => s.SetProperty(r => r.ExpiresAt, expired));
        await Run("DELETE", "", Delete);
        Assert.Equal(2, calls);
        Assert.Equal(1, await records.CountAsync());
    }

    [Fact]
    public async Task FailureAfterBusinessCommit_BlocksReexecution()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("POST", "same", async db =>
        {
            db.Accruals.Add(new Accrual(UserId, 10, DateTimeOffset.UtcNow, AccrualType.Expense));
            await new UnitOfWork(db).SaveChangesAsync();
            throw new InvalidOperationException("failure after commit");
        }));
        var retry = await Run("POST", "same", _ => throw new InvalidOperationException("must not execute"),
            http => Assert.Equal("pending", http.Response.Headers["Idempotency-Status"].ToString()));
        Assert.IsType<ConflictObjectResult>(retry);
        var mismatch = await Run("POST", "different", _ => throw new InvalidOperationException("must not execute"),
            http => Assert.False(http.Response.Headers.ContainsKey("Idempotency-Status")));
        Assert.IsType<ConflictObjectResult>(mismatch);
        await using var verify = NewDb();
        Assert.Equal(1, await verify.Accruals.CountAsync());
    }

    [Fact]
    public async Task SimultaneousFirstWrites_AreProtectedByUniqueConstraint()
    {
        var arrived = 0;
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IActionResult> Action(AppDbContext db)
        {
            db.Accruals.Add(new Accrual(UserId, 10, DateTimeOffset.UtcNow, AccrualType.Expense));
            if (Interlocked.Increment(ref arrived) == 2) bothReady.TrySetResult();
            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await new UnitOfWork(db).SaveChangesAsync();
            return new OkObjectResult(new { type = AccrualType.Expense });
        }
        var responses = await Task.WhenAll(Run("POST", "same", Action), Run("POST", "same", Action));
        Assert.Single(responses, r => r is ConflictObjectResult or ContentResult);
        await using var verify = NewDb();
        Assert.Equal(1, await verify.Accruals.CountAsync());
    }
}
