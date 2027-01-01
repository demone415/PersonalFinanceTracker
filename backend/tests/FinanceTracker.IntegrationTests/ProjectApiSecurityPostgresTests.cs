using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using FinanceTracker.Api.Common;
using FinanceTracker.Api.Controllers;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Application.Features.Projects;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ProjectApiSecurityPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid admin = Guid.NewGuid();

    private async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserService>(s => {
            var http = s.GetRequiredService<IHttpContextAccessor>().HttpContext!;
            return new User(Guid.Parse(http.Request.Headers["X-User"].ToString()), http.Request.Headers["X-Admin"] == "true");
        });
        builder.Services.AddScoped(s => fixture.Context(s.GetRequiredService<ICurrentUserService>()));
        builder.Services.AddScoped<IApplicationDbContext>(s => s.GetRequiredService<AppDbContext>());
        builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();
        builder.Services.AddScoped<IUserExistence, UserExistence>();
        builder.Services.AddSingleton(Mock.Of<IDashboardCache>());
        builder.Services.AddScoped<ProjectService>();
        builder.Services.AddScoped<AccrualService>();
        builder.Services.AddScoped<IValidator<CreateProjectRequest>, CreateProjectRequestValidator>();
        builder.Services.AddScoped<IValidator<UpdateProjectRequest>, UpdateProjectRequestValidator>();
        builder.Services.AddControllers(o => { o.Filters.Add<ValidationFilter>(); o.Filters.Add<IdempotencyFilter>(); })
            .AddApplicationPart(typeof(ProjectsController).Assembly);
        builder.Services.AddAuthorization();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
        var app = builder.Build();
        app.UseExceptionHandler();
        app.Use(async (context, next) => {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, context.Request.Headers["X-User"].ToString())], "test"));
            await next();
        });
        app.Use(async (context, next) => { context.Request.EnableBuffering(); await next(); });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, Guid user,
        bool isAdmin = false, object? body = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-User", user.ToString());
        if (isAdmin) request.Headers.Add("X-Admin", "true");
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task AdminCrudAndRoleChange_DoNotExposeOrRepeatForeignProject()
    {
        await using (var seed = fixture.Context(new User(admin, true)))
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other}), ({admin})");
        var (app, client) = await StartAsync();
        await using (app)
        using (client)
        {
            // A pre-upgrade reservation remains blocking, including when pending.
            var legacyBytes = System.Text.Encoding.UTF8.GetBytes("\napplication/json\nutf-8\n{\"name\":\"Legacy\"}");
            var legacyFingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(legacyBytes));
            await using (var legacyDb = fixture.Context(new User(admin, true)))
            {
                legacyDb.IdempotencyRecords.Add(new IdempotencyRecord("legacy", admin, "POST", "/api/v1/projects", legacyFingerprint));
                await new UnitOfWork(legacyDb).SaveChangesAsync();
            }
            Assert.Equal(HttpStatusCode.Conflict, (await Send(client, HttpMethod.Post, "/api/v1/projects", admin, true, new { name = "Legacy" }, "legacy")).StatusCode);
            var payload = new { name = "Owner project", userId = owner };
            var first = await Send(client, HttpMethod.Post, "/api/v1/projects", admin, true, payload, "post-role");
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            var project = (await first.Content.ReadFromJsonAsync<ProjectDto>())!;
            Assert.Equal(owner, project.UserId);
            var replay = await Send(client, HttpMethod.Post, "/api/v1/projects", admin, true, payload, "post-role");
            Assert.Equal(project.Id, (await replay.Content.ReadFromJsonAsync<ProjectDto>())!.Id);
            Assert.Equal(HttpStatusCode.Conflict, (await Send(client, HttpMethod.Post, "/api/v1/projects", admin, true, new { name = "Different", userId = owner }, "post-role")).StatusCode);
            var lostRole = await Send(client, HttpMethod.Post, "/api/v1/projects", admin, false, payload, "post-role");
            Assert.Equal(HttpStatusCode.Conflict, lostRole.StatusCode);
            Assert.DoesNotContain("Owner project", await lostRole.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Get, $"/api/v1/projects/{project.Id}", other)).StatusCode);
            var otherList = await Send(client, HttpMethod.Get, "/api/v1/projects", other);
            Assert.Equal(HttpStatusCode.OK, otherList.StatusCode);
            Assert.DoesNotContain("Owner project", await otherList.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Put, $"/api/v1/projects/{project.Id}", other, false, new { name = "Hijack" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(client, HttpMethod.Post, "/api/v1/projects", other, false, payload)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(client, HttpMethod.Post, "/api/v1/projects", other, false, new { name = "" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Put, $"/api/v1/projects/{project.Id}", admin, true, new { name = "Updated" })).StatusCode);
            Assert.Equal("Updated", (await (await Send(client, HttpMethod.Get, $"/api/v1/projects/{project.Id}", owner)).Content.ReadFromJsonAsync<ProjectDto>())!.Name);
            Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Delete, $"/api/v1/projects/{project.Id}", admin, true)).StatusCode);
            await using var verify = fixture.Context(new User(admin, true));
            Assert.Equal(0, await verify.Projects.CountAsync(p => p.UserId == owner));
        }
    }

    [Fact]
    public async Task BulkAssignment_IsAtomicAndIdempotent_AndRejectsCrossOwnerLinks()
    {
        var project = new Project(owner, "Trip");
        var a = new Accrual(owner, 10, DateTimeOffset.UtcNow, AccrualType.Expense);
        var b = new Accrual(owner, 20, DateTimeOffset.UtcNow, AccrualType.Expense);
        var foreign = new Accrual(other, 30, DateTimeOffset.UtcNow, AccrualType.Expense);
        await using (var seed = fixture.Context(new User(admin, true)))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other}), ({admin})");
            seed.Projects.Add(project);
            seed.Accruals.AddRange(a, b, foreign);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        var (app, client) = await StartAsync();
        await using (app)
        using (client)
        {
            var path = "/api/v1/accruals/bulk/project";
            var mixed = new { accrualIds = new[] { a.Id, foreign.Id }, projectId = project.Id };
            Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Put, path, admin, true, mixed)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Put, path, owner, false, mixed)).StatusCode);
            await using (var check = fixture.Context(new User(admin, true)))
                Assert.All(await check.Accruals.Where(x => x.Id == a.Id || x.Id == foreign.Id).ToListAsync(), x => Assert.Null(x.ProjectId));
            var valid = new { accrualIds = new[] { a.Id, b.Id }, projectId = project.Id };
            Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Put, path, owner, false, valid, "bulk-key")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Put, path, owner, false, valid, "bulk-key")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Send(client, HttpMethod.Put, path, owner, false, new { accrualIds = new[] { a.Id, b.Id }, projectId = (Guid?)null }, "bulk-key")).StatusCode);
            await using var verify = fixture.Context(new User(admin, true));
            Assert.Equal(2, await verify.Accruals.CountAsync(x => (x.Id == a.Id || x.Id == b.Id) && x.ProjectId == project.Id));
            Assert.Null((await verify.Accruals.SingleAsync(x => x.Id == foreign.Id)).ProjectId);
        }
    }
}
